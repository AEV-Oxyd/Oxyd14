using System.Numerics;
using Content.Shared._Oxyd.OxydGunSystem;
using Content.Shared._Oxyd.ZLevels.Components;
using Content.Shared._Oxyd.ZLevels.Events;
using Content.Shared._Oxyd.ZLevels.Systems;
using Content.Shared.Movement.Pulling.Systems;
using Content.Shared.Projectiles;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Events;
using Robust.Shared.Timing;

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
    EntityUid TargetGridUid,
    int StairCount = 1,
    float CursorMinAlong = 0.05f);

/// <summary>
/// Stack-allocated 4-slot direct-mapped 8x8 chunk cache for <see cref="ZOpeningChunk.OccluderMask"/>.
/// Maps any 2x2 chunk neighborhood to 4 distinct slots via <c>(cx &amp; 1) | ((cy &amp; 1) &lt;&lt; 1)</c>,
/// eliminating redundant dictionary lookups and 112-byte <see cref="ZOpeningChunk"/> struct copies across
/// DDA steps, wall-skin boundary checks, and consecutive rays in a parallel worker batch.
/// </summary>
public struct StairOccluderChunkCache
{
    private int _cx0, _cy0;
    private ulong _mask0;
    private int _cx1, _cy1;
    private ulong _mask1;
    private int _cx2, _cy2;
    private ulong _mask2;
    private int _cx3, _cy3;
    private ulong _mask3;

    public static StairOccluderChunkCache Create()
    {
        return new StairOccluderChunkCache
        {
            _cx0 = int.MinValue,
            _cy0 = int.MinValue,
            _cx1 = int.MinValue,
            _cy1 = int.MinValue,
            _cx2 = int.MinValue,
            _cy2 = int.MinValue,
            _cx3 = int.MinValue,
            _cy3 = int.MinValue,
        };
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public bool IsTileOccluded(Dictionary<Vector2i, ZOpeningChunk> chunks, int tx, int ty)
    {
        var cx = tx >> 3;
        var cy = ty >> 3;
        var bit = 1UL << (((ty & 7) << 3) | (tx & 7));

        switch ((cx & 1) | ((cy & 1) << 1))
        {
            case 0:
                if (_cx0 != cx || _cy0 != cy)
                {
                    _cx0 = cx;
                    _cy0 = cy;
                    _mask0 = chunks.TryGetValue(new Vector2i(cx, cy), out var chunk) ? chunk.OccluderMask : 0UL;
                }

                return (_mask0 & bit) != 0UL;

            case 1:
                if (_cx1 != cx || _cy1 != cy)
                {
                    _cx1 = cx;
                    _cy1 = cy;
                    _mask1 = chunks.TryGetValue(new Vector2i(cx, cy), out var chunk) ? chunk.OccluderMask : 0UL;
                }

                return (_mask1 & bit) != 0UL;

            case 2:
                if (_cx2 != cx || _cy2 != cy)
                {
                    _cx2 = cx;
                    _cy2 = cy;
                    _mask2 = chunks.TryGetValue(new Vector2i(cx, cy), out var chunk) ? chunk.OccluderMask : 0UL;
                }

                return (_mask2 & bit) != 0UL;

            default:
                if (_cx3 != cx || _cy3 != cy)
                {
                    _cx3 = cx;
                    _cy3 = cy;
                    _mask3 = chunks.TryGetValue(new Vector2i(cx, cy), out var chunk) ? chunk.OccluderMask : 0UL;
                }

                return (_mask3 & bit) != 0UL;
        }
    }
}

/// <summary>
/// Auto-links complementary lower/upper <see cref="ZStairComponent"/> pairs across Z-levels,
/// enforces directional back-wall collision blocking (keeping entrance and sides open),
/// computes viewer-oriented wall-clipped stair portal cones, and resolves cross-stair cursor picking onto Deck <c>+1</c>.
/// </summary>
public sealed partial class SharedZStairSystem : EntitySystem
{
    [Dependency] private IGameTiming _timing = default!;
    [Dependency] private SharedMapSystem _map = default!;
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private SharedZLevelsSystem _zLevels = default!;
    [Dependency] private ZOpeningCacheSystem _openingCache = default!;
    [Dependency] private PullingSystem _pulling = default!;

    private EntityQuery<ZStairComponent> _stairQuery;
    private EntityQuery<ZStairStepComponent> _stairStepQuery;
    private EntityQuery<ZLevelHighGroundComponent> _highGroundQuery;
    private EntityQuery<ZPhysicsComponent> _zPhysQuery;
    private EntityQuery<PhysicsComponent> _physicsQuery;
    private EntityQuery<OxydProjectileComponent> _oxydProjQuery;
    private EntityQuery<ProjectileComponent> _vanillaProjQuery;
    private EntityQuery<MapGridComponent> _gridQuery;
    private EntityQuery<TransformComponent> _xformQuery;

    public const float MaxPortalHalfFovRad = 44f * MathF.PI / 180f;
    public const float MaxPortalEdgeAngleRad = 80f * MathF.PI / 180f;
    public const float ProjectileMinSpeedSq = 0.25f;
    public const float ProjectileDirDotThreshold = 0.25f;
    public const float ProjectileSweepStepMeters = 0.35f;

    private const float BackWallPassThreshold = 0.36f;
    private const float StairOccluderFrontDepth = 0.28f;
    private const float StairOccluderHalfWidth = 0.50f;
    private const float StairSeamAdvanceOffset = 0.52f;
    private const float StairPairedMouthInset = 0.48f;
    private const float ForwardTraversalSpeedThreshold = 0.15f;
    private const float BackPortalCutoff = -0.62f;
    private const float WallBackFaceEpsilon = 0.005f;
    private const float RayOriginTileHalfMargin = 0.495f;
    private const float CornerEpsilon = 1e-5f;
    private const float CompoundAlignDotThreshold = 0.98f;
    private const float CompoundRowToleranceRatio = 0.18f;
    private const float CompoundAdjacentGapRatio = 1.18f;
    private static readonly TimeSpan StairTransitionCollisionGrace = TimeSpan.FromSeconds(0.25);

    private readonly List<Entity<ZStairComponent>> _cursorCandidatesScratch = new();
    private readonly List<StairPortalFrustum> _cursorFrustumsScratch = new();
    private readonly List<CompoundStairCandidate> _compoundEntriesScratch = new(16);
    private readonly List<(float Lateral, CompoundStairCandidate Entry)> _compoundRowScratch = new(16);
    private bool[] _compoundVisitedScratch = Array.Empty<bool>();

    public override void Initialize()
    {
        base.Initialize();

        _stairQuery = GetEntityQuery<ZStairComponent>();
        _stairStepQuery = GetEntityQuery<ZStairStepComponent>();
        _highGroundQuery = GetEntityQuery<ZLevelHighGroundComponent>();
        _zPhysQuery = GetEntityQuery<ZPhysicsComponent>();
        _physicsQuery = GetEntityQuery<PhysicsComponent>();
        _oxydProjQuery = GetEntityQuery<OxydProjectileComponent>();
        _vanillaProjQuery = GetEntityQuery<ProjectileComponent>();
        _gridQuery = GetEntityQuery<MapGridComponent>();
        _xformQuery = GetEntityQuery<TransformComponent>();
    }

    [SubscribeLocalEvent]
    private void OnStairPreventCollide(Entity<ZStairComponent> ent, ref PreventCollideEvent args)
    {
        if (args.Cancelled)
            return;

        // Bullets and projectiles must never be absorbed by a stair's directional back-wall fixture.
        // ServerZStairSystem post-physics teleportation routes projectiles traversing the stair onto
        // the paired deck; non-traversing projectiles pass cleanly without snagging.
        if (_oxydProjQuery.HasComp(args.OtherEntity) || _vanillaProjQuery.HasComp(args.OtherEntity))
        {
            args.Cancelled = true;
            return;
        }

        if (!args.OurFixture.Hard || !args.OtherFixture.Hard)
            return;

        if (!_xformQuery.TryComp(ent.Owner, out var stairXform) || !stairXform.Anchored ||
            !_xformQuery.TryComp(args.OtherEntity, out var otherXform))
        {
            return;
        }

        // Entities already on the stair ramp / transitioning decks (or pulled by one) pass freely.
        if (_zPhysQuery.TryComp(args.OtherEntity, out var zPhys) &&
            (zPhys.AscendingStair ||
             zPhys.DescendingStair ||
             zPhys.CachedStickyGround ||
             zPhys.LocalPosition > 0.20f ||
             (zPhys.LastStairTransitionDir != 0 &&
              _timing.CurTime < zPhys.LastStairTransitionTime + StairTransitionCollisionGrace)))
        {
            args.Cancelled = true;
            return;
        }

        if (_pulling.GetPuller(args.OtherEntity) is { } puller &&
            _zPhysQuery.TryComp(puller, out var pullerZPhys) &&
            (pullerZPhys.AscendingStair ||
             pullerZPhys.DescendingStair ||
             pullerZPhys.CachedStickyGround ||
             pullerZPhys.LocalPosition > 0.20f ||
             (pullerZPhys.LastStairTransitionDir != 0 &&
              _timing.CurTime < pullerZPhys.LastStairTransitionTime + StairTransitionCollisionGrace)))
        {
            args.Cancelled = true;
            return;
        }

        // The directional back-wall fixture sits on the edge in the direction the stairs point
        // (+Y on ZStairLower, -Y on ZStairUpper). Approaching from the entrance or either open side
        // puts the entity center at along < BackWallPassThreshold -> cancel collision so sides & front stay open;
        // fast-moving entities actively traversing forward along blockDir (up ZStairLower or down ZStairUpper)
        // also pass freely so high speed never snags on the back-wall fixture before ZPhysics transitions decks;
        // approaching from behind (along >= BackWallPassThreshold, moving against blockDir) collides solidly like a wall.
        var stairWorldPos = _transform.GetWorldPosition(stairXform);
        var otherWorldPos = _transform.GetWorldPosition(otherXform);
        var blockDir = GetStairPointingWorldDir(ent);
        var along = Vector2.Dot(otherWorldPos - stairWorldPos, blockDir);

        if (along < BackWallPassThreshold)
        {
            args.Cancelled = true;
            return;
        }

        if (_physicsQuery.TryComp(args.OtherEntity, out var otherBody) &&
            Vector2.Dot(otherBody.LinearVelocity, blockDir) > ForwardTraversalSpeedThreshold)
        {
            args.Cancelled = true;
        }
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
        if (args.Transform.Anchored)
            TryAutoLink(ent);
        else
            Unlink(ent);

        var ev = new ZStairStateChangedEvent(ent.Owner, Removed: !args.Transform.Anchored);
        RaiseLocalEvent(ref ev);
    }

    [SubscribeLocalEvent]
    private void OnStairMove(Entity<ZStairComponent> ent, ref MoveEvent args)
    {
        if (!args.Component.Anchored || args.OldRotation == args.NewRotation)
            return;

        Unlink(ent);
        TryAutoLink(ent);

        var ev = new ZStairStateChangedEvent(ent.Owner, Removed: false);
        RaiseLocalEvent(ref ev);
    }

    [SubscribeLocalEvent]
    private void OnTileChanged(ref TileChangedEvent args)
    {
        if (args.Changes.Length == 0 || Count<ZStairComponent>() == 0)
            return;

        var gridUid = args.Entity.Owner;
        var grid = args.Entity.Comp;
        for (var i = 0; i < args.Changes.Length; i++)
        {
            var tile = args.Changes[i].GridIndices;
            RelinkStairsOnTile(gridUid, grid, tile);
            if (_zLevels.TryResolveAlignedTile(gridUid, tile, -1, out var belowGridUid, out var belowGrid, out var belowTile))
                RelinkStairsOnTile(belowGridUid, belowGrid, belowTile);
        }
    }

    private void RelinkStairsOnTile(EntityUid gridUid, MapGridComponent grid, Vector2i tile)
    {
        var anchored = _map.GetAnchoredEntitiesEnumerator(gridUid, grid, tile);
        while (anchored.MoveNext(out var candidate))
        {
            if (_stairQuery.TryComp(candidate.Value, out var stair))
                TryAutoLink((candidate.Value, stair));
        }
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
    /// Computes the cardinal grid-local travel direction (entering from the stair sprite's facing side
    /// and walking forward through the tile) for either a lower or upper stair entity.
    /// For <see cref="Angle.Zero"/> (sprite facing South / enter from South), returns <c>(0, +1)</c> (North).
    /// </summary>
    public Vector2i GetLocalForwardTileDir(EntityUid stairUid, TransformComponent? xform = null)
    {
        if (!_xformQuery.Resolve(stairUid, ref xform, false))
            return new Vector2i(0, 1);

        var localForward = new Vector2(0f, 1f);
        if (_highGroundQuery.TryComp(stairUid, out var hg) &&
            hg.HeightCurve.Count >= 2 &&
            hg.HeightCurve[^1] < hg.HeightCurve[0])
        {
            localForward = new Vector2(0f, -1f);
        }

        var rotated = xform.LocalRotation.RotateVec(localForward);
        var tileDir = new Vector2i((int) MathF.Round(rotated.X), (int) MathF.Round(rotated.Y));
        return tileDir == Vector2i.Zero ? new Vector2i(0, 1) : tileDir;
    }

    /// <summary>
    /// Computes the cardinal grid-local staircase ascent direction (<c>+forward</c> for lower stairs,
    /// <c>-forward</c> for upper stairs whose sprite faces the upper entry side).
    /// </summary>
    public Vector2i GetLocalAscentTileDir(EntityUid stairUid, TransformComponent? xform = null)
    {
        var forward = GetLocalForwardTileDir(stairUid, xform);
        return _stairQuery.TryComp(stairUid, out var stair) && stair.IsUpper ? -forward : forward;
    }

    /// <summary>
    /// Attempts to pair <paramref name="ent"/> with its directly stacked complementary teleport stair on <c>z ± 1</c>:
    /// a lower teleport stair (<c>!IsUpper</c>) at <c>tile</c> on Deck <c>z</c> pairs ONLY with an opposite-facing
    /// upper teleport stair (<c>IsUpper</c>, rotated 180° so its sprite faces its entry side) directly above at
    /// <c>tile</c> on Deck <c>z + 1</c>, AND only when the tile between them (on Deck <c>z + 1</c>) is open.
    /// </summary>
    public bool TryAutoLink(Entity<ZStairComponent> ent)
    {
        if (TerminatingOrDeleted(ent.Owner) ||
            !ent.Comp.IsTeleportTile ||
            !_xformQuery.TryComp(ent.Owner, out var xform) ||
            !xform.Anchored)
        {
            return false;
        }

        if (xform.GridUid is not { } gridUid || !_gridQuery.TryComp(gridUid, out var grid))
            return false;

        var deltaZ = ent.Comp.IsUpper ? -1 : 1;
        var tile = _map.LocalToTile(gridUid, grid, xform.Coordinates);

        if (!_zLevels.IsVerticalPassageOpen(gridUid, grid, tile, deltaZ))
        {
            Unlink(ent);
            return false;
        }

        var forwardTileDir = GetLocalForwardTileDir(ent.Owner, xform);

        // Lower and upper teleport stairs are stacked directly above/below one another at the same tile,
        // facing opposite directions (each entered from its own approach step side).
        var partnerSearchTile = tile;

        if (!_zLevels.TryResolveAlignedTile(gridUid, partnerSearchTile, deltaZ, out var targetGridUid, out var targetGrid, out var targetTile))
        {
            Unlink(ent);
            return false;
        }

        foreach (var candidate in _map.GetAnchoredEntities(targetGridUid, targetGrid, targetTile))
        {
            if (candidate == ent.Owner || TerminatingOrDeleted(candidate))
                continue;

            if (!_stairQuery.TryComp(candidate, out var other) ||
                !other.IsTeleportTile ||
                other.IsUpper == ent.Comp.IsUpper)
            {
                continue;
            }

            // Partner must face opposite along the shared seam (entered from the opposite end of the staircase).
            if (GetLocalForwardTileDir(candidate) != -forwardTileDir)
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

        Unlink(ent);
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
    /// Computes the world-space travel direction (entering from the stair sprite's facing side and moving
    /// across the tile toward its paired deck) for either a lower or upper stair entity.
    /// </summary>
    public Vector2 GetStairForwardWorldDir(EntityUid stairUid)
    {
        var worldRot = _transform.GetWorldRotation(stairUid);
        var localForward = new Vector2(0f, 1f);
        if (_highGroundQuery.TryComp(stairUid, out var hg) &&
            hg.HeightCurve.Count >= 2 &&
            hg.HeightCurve[^1] < hg.HeightCurve[0])
        {
            localForward = new Vector2(0f, -1f);
        }

        var dir = worldRot.RotateVec(localForward);
        return dir.LengthSquared() > 1e-6f ? Vector2.Normalize(dir) : Vector2.UnitY;
    }

    /// <summary>
    /// Computes the world-space staircase ascent direction (<c>+forward</c> for lower stairs,
    /// <c>-forward</c> for upper stairs).
    /// </summary>
    public Vector2 GetStairAscentWorldDir(EntityUid stairUid)
    {
        var forward = GetStairForwardWorldDir(stairUid);
        return _stairQuery.TryComp(stairUid, out var stair) && stair.IsUpper ? -forward : forward;
    }

    /// <summary>
    /// Computes the world-space direction the stair points toward its destination deck:
    /// always <c>+forward</c> (local <c>+Y</c> rotated into world space, away from the sprite's entry side).
    /// Also corresponds to the edge where the stair's directional back-wall blocks entry from behind.
    /// </summary>
    public Vector2 GetStairPointingWorldDir(Entity<ZStairComponent> stair)
    {
        return GetStairForwardWorldDir(stair.Owner);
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
        out float visibilityAlpha,
        float portalStartOffset = 0f)
    {
        leftAngle = 0f;
        rightAngle = 0f;
        effectiveReach = 0f;
        visibilityAlpha = 0f;

        var toEye = eyeWorldPos - apertureCenterWorld;
        var frontDist = -Vector2.Dot(toEye, forwardDirWorld);
        var sideOffset = Vector2.Dot(toEye, rightDirWorld);

        // Viewer is behind the stair's back wall -> cannot see through the solid back of the staircase.
        // Back wall sits 0.5m forward of the stair tile center, i.e., (0.5 - portalStartOffset) ahead of apertureCenterWorld.
        var backCutoff = MathF.Min(-0.12f, BackPortalCutoff + portalStartOffset);
        if (frontDist <= backCutoff)
            return false;

        // Smooth blend = 1 while standing on the stair tile itself (all the way up to the back-wall rim
        // before deck transition) so crossing apertureCenter never snaps or narrows prematurely.
        var stairCenterFrontDist = frontDist - portalStartOffset;
        var sideProx = 1f - SmoothStep(0.45f, 0.85f, MathF.Abs(sideOffset));
        var frontProx = SmoothStep(BackPortalCutoff, -0.46f, stairCenterFrontDist) * (1f - SmoothStep(0.35f, 0.95f, stairCenterFrontDist));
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

        // Match the vision cone's edges to the geometric shadow cast by the stair's [-0.5, 0.5] x [0.22, 0.50]
        // occluder so the stair portal aligns with the same-deck FOV shadow at all distances and angles.
        var occFrontDist = MathF.Max(0.15f, frontDist - StairOccluderFrontDepth);
        var geomLeftAngle = MathF.Atan2(-StairOccluderHalfWidth - sideOffset, occFrontDist);
        var geomRightAngle = MathF.Atan2(StairOccluderHalfWidth - sideOffset, occFrontDist);

        var blendedLeft = MathHelper.Lerp(geomLeftAngle, -MaxPortalHalfFovRad, onStairBlend);
        var blendedRight = MathHelper.Lerp(geomRightAngle, MaxPortalHalfFovRad, onStairBlend);

        leftAngle = Math.Clamp(blendedLeft, -MaxPortalEdgeAngleRad, MaxPortalEdgeAngleRad);
        rightAngle = Math.Clamp(blendedRight, -MaxPortalEdgeAngleRad, MaxPortalEdgeAngleRad);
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
        if (xform.GridUid is { } gridUid &&
            _gridQuery.TryComp(gridUid, out var grid) &&
            !_zLevels.IsVerticalPassageOpen(gridUid, grid, _map.LocalToTile(gridUid, grid, xform.Coordinates), deltaZ))
        {
            return false;
        }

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
                out var visibilityAlpha,
                portalStartOffset: startOffset))
        {
            return false;
        }

        var targetGridUid = ResolveTargetDeckGrid(xform, stairWorldPos, deltaZ, targetMapComp.MapId);
        var cursorMinAlong = MathF.Max(0.05f, 0.45f - startOffset);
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
            targetGridUid,
            CursorMinAlong: cursorMinAlong);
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
        var chunkCache = StairOccluderChunkCache.Create();
        return RayCastTargetDeckWallLocal(cache, tileSize, originLocal, dirLocal, maxRange, ref chunkCache, out hitWall);
    }

    /// <summary>
    /// Chunk-cached overload of <see cref="RayCastTargetDeckWallLocal(ZOpeningCacheComponent, float, Vector2, Vector2, float, out bool)"/>.
    /// Thread-safe for concurrent read-only parallel ray batches as long as each worker maintains its own
    /// <paramref name="chunkCache"/> and <paramref name="cache"/> is not mutated while rays execute.
    /// </summary>
    public static float RayCastTargetDeckWallLocal(
        ZOpeningCacheComponent cache,
        float tileSize,
        Vector2 originLocal,
        Vector2 dirLocal,
        float maxRange,
        ref StairOccluderChunkCache chunkCache,
        out bool hitWall)
    {
        hitWall = false;
        var chunks = cache.Chunks;
        if (tileSize <= 0f || maxRange <= 0f || chunks.Count == 0)
            return maxRange;

        var invTileSize = 1f / tileSize;
        var gx = originLocal.X * invTileSize;
        var gy = originLocal.Y * invTileSize;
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
                var occSideX = chunkCache.IsTileOccluded(chunks, nextX, ty);
                var occSideY = chunkCache.IsTileOccluded(chunks, tx, nextY);
                var occDiag = chunkCache.IsTileOccluded(chunks, nextX, nextY);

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
                        chunks,
                        ref chunkCache,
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

                if (chunkCache.IsTileOccluded(chunks, tx, ty))
                {
                    return TraverseWallSkin(
                        chunks,
                        ref chunkCache,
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

                if (chunkCache.IsTileOccluded(chunks, tx, ty))
                {
                    return TraverseWallSkin(
                        chunks,
                        ref chunkCache,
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
        Dictionary<Vector2i, ZOpeningChunk> chunks,
        ref StairOccluderChunkCache chunkCache,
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
                if (stepX == 0 || !chunkCache.IsTileOccluded(chunks, nextX, ty))
                {
                    var exitX = MathF.Max(tEnter, tMaxX - backEps);
                    hitWall = true;
                    return MathF.Min(maxRange, exitX);
                }

                if (stepY != 0 && !chunkCache.IsTileOccluded(chunks, nextX, ty - stepY))
                {
                    // Next wall tile along X has an exposed front face facing the viewer: continue along wall skin.
                    tx = nextX;
                    tMaxX += tDeltaX;
                }
                else if (stepY != 0 && !chunkCache.IsTileOccluded(chunks, tx, ty - stepY))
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
                if (stepY == 0 || !chunkCache.IsTileOccluded(chunks, tx, nextY))
                {
                    var exitY = MathF.Max(tEnter, tMaxY - backEps);
                    hitWall = true;
                    return MathF.Min(maxRange, exitY);
                }

                if (stepX != 0 && !chunkCache.IsTileOccluded(chunks, tx - stepX, nextY))
                {
                    // Next wall tile along Y has an exposed front face facing the viewer: continue along wall skin.
                    ty = nextY;
                    tMaxY += tDeltaY;
                }
                else if (stepX != 0 && !chunkCache.IsTileOccluded(chunks, tx - stepX, ty))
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

        if (xform.GridUid is { } gridUid &&
            _gridQuery.TryComp(gridUid, out var grid) &&
            !_zLevels.IsVerticalPassageOpen(gridUid, grid, _map.LocalToTile(gridUid, grid, xform.Coordinates), +1))
        {
            return false;
        }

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

        if (xform.GridUid is { } gridUid &&
            _gridQuery.TryComp(gridUid, out var grid) &&
            !_zLevels.IsVerticalPassageOpen(gridUid, grid, _map.LocalToTile(gridUid, grid, xform.Coordinates), -1))
        {
            return false;
        }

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

    private readonly record struct CompoundStairCandidate(
        EntityUid GridUid,
        bool IsUpper,
        MapId TargetMapId,
        EntityUid TargetGridUid,
        float TileSize,
        float EffectiveHalfWidth,
        StairPortalFrustum Frustum);

    /// <summary>
    /// Groups laterally adjacent, co-planar, same-facing staircases into single extended compound
    /// <see cref="StairPortalFrustum"/> polygons so side-by-side stairs merge cleanly into one
    /// continuous rendered vision fan and unified outer highlight with zero overlapping seams.
    /// </summary>
    public void BuildCompoundStairFrustums(
        IReadOnlyList<Entity<ZStairComponent>> candidates,
        Vector2 eyeWorldPos,
        List<StairPortalFrustum> results)
    {
        results.Clear();
        if (candidates.Count == 0)
            return;

        _compoundEntriesScratch.Clear();
        for (var i = 0; i < candidates.Count; i++)
        {
            var stair = candidates[i];
            if (TerminatingOrDeleted(stair.Owner) || !_xformQuery.TryComp(stair.Owner, out var xform) || !xform.Anchored)
                continue;

            if (!TryComputeStairPortalFrustum(stair, eyeWorldPos, out var single))
                continue;

            var gridUid = xform.GridUid ?? EntityUid.Invalid;
            var tileSize = gridUid.IsValid() && _gridQuery.TryComp(gridUid, out var grid) && grid.TileSize > 0f
                ? grid.TileSize
                : 1f;
            var effHalf = MathF.Min(single.HalfWidth, RayOriginTileHalfMargin * tileSize);

            _compoundEntriesScratch.Add(new CompoundStairCandidate(
                gridUid,
                stair.Comp.IsUpper,
                single.TargetMapId,
                single.TargetGridUid,
                tileSize,
                effHalf,
                single));
        }

        var entryCount = _compoundEntriesScratch.Count;
        if (entryCount == 0)
            return;

        if (_compoundVisitedScratch.Length < entryCount)
            _compoundVisitedScratch = new bool[Math.Max(entryCount, 16)];
        else
            Array.Clear(_compoundVisitedScratch, 0, entryCount);

        var visited = _compoundVisitedScratch;
        var rowGroup = _compoundRowScratch;

        for (var i = 0; i < entryCount; i++)
        {
            if (visited[i])
                continue;

            visited[i] = true;
            var seed = _compoundEntriesScratch[i];
            var seedForward = seed.Frustum.ForwardWorld;
            var seedRight = seed.Frustum.RightWorld;
            var seedOrigin = seed.Frustum.OriginWorld;
            var rowTol = seed.TileSize * CompoundRowToleranceRatio;

            rowGroup.Clear();
            rowGroup.Add((0f, seed));

            for (var j = i + 1; j < entryCount; j++)
            {
                if (visited[j])
                    continue;

                var other = _compoundEntriesScratch[j];
                if (other.IsUpper != seed.IsUpper ||
                    other.TargetMapId != seed.TargetMapId ||
                    other.TargetGridUid != seed.TargetGridUid ||
                    other.GridUid != seed.GridUid)
                {
                    continue;
                }

                if (Vector2.Dot(other.Frustum.ForwardWorld, seedForward) < CompoundAlignDotThreshold)
                    continue;

                var delta = other.Frustum.OriginWorld - seedOrigin;
                if (MathF.Abs(Vector2.Dot(delta, seedForward)) > rowTol)
                    continue;

                visited[j] = true;
                var lateral = Vector2.Dot(delta, seedRight);
                rowGroup.Add((lateral, other));
            }

            if (rowGroup.Count == 1)
            {
                results.Add(seed.Frustum);
                continue;
            }

            rowGroup.Sort(static (a, b) => a.Lateral.CompareTo(b.Lateral));

            var maxGap = seed.TileSize * CompoundAdjacentGapRatio;
            var runStart = 0;
            for (var k = 1; k <= rowGroup.Count; k++)
            {
                var breakRun = k == rowGroup.Count || (rowGroup[k].Lateral - rowGroup[k - 1].Lateral) > maxGap;
                if (!breakRun)
                    continue;

                var runCount = k - runStart;
                if (runCount == 1)
                {
                    results.Add(rowGroup[runStart].Entry.Frustum);
                }
                else
                {
                    var leftItem = rowGroup[runStart];
                    var rightItem = rowGroup[k - 1];
                    var leftEdge = leftItem.Lateral - leftItem.Entry.EffectiveHalfWidth;
                    var rightEdge = rightItem.Lateral + rightItem.Entry.EffectiveHalfWidth;
                    var compoundHalfWidth = MathF.Max(0.25f, 0.5f * (rightEdge - leftEdge));
                    var compoundCenter = seedOrigin + seedRight * (0.5f * (leftEdge + rightEdge));

                    var minLeftAngle = float.PositiveInfinity;
                    var maxRightAngle = float.NegativeInfinity;
                    var maxRange = 0f;
                    var maxAlpha = 0f;
                    var minCursorAlong = float.PositiveInfinity;

                    for (var m = runStart; m < k; m++)
                    {
                        var f = rowGroup[m].Entry.Frustum;
                        if (f.LeftAngle < minLeftAngle)
                            minLeftAngle = f.LeftAngle;
                        if (f.RightAngle > maxRightAngle)
                            maxRightAngle = f.RightAngle;
                        if (f.MaxRange > maxRange)
                            maxRange = f.MaxRange;
                        if (f.VisibilityAlpha > maxAlpha)
                            maxAlpha = f.VisibilityAlpha;
                        if (f.CursorMinAlong < minCursorAlong)
                            minCursorAlong = f.CursorMinAlong;
                    }

                    results.Add(new StairPortalFrustum(
                        compoundCenter,
                        seedRight,
                        seedForward,
                        compoundHalfWidth,
                        minLeftAngle,
                        maxRightAngle,
                        maxRange,
                        maxAlpha,
                        seed.TargetMapId,
                        seed.TargetGridUid,
                        StairCount: runCount,
                        CursorMinAlong: minCursorAlong));
                }

                runStart = k;
            }
        }
    }

    /// <summary>
    /// Resolves a world-space cursor click on Deck <c>0</c> onto Deck <c>+1</c> if it falls inside an
    /// active viewer-oriented upward <see cref="ZStairComponent"/> (or compound side-by-side staircase)
    /// portal cone (respecting target-deck walls), enabling seamless cross-stair aiming matching the
    /// rendered perspective portal.
    /// </summary>
    public bool TryResolveCursorThroughUpwardStairPortal(
        MapCoordinates cursorPos,
        Vector2? viewerEyeWorldPos,
        out MapCoordinates upperCursorPos)
    {
        upperCursorPos = cursorPos;
        if (cursorPos.MapId == MapId.Nullspace)
            return false;

        _cursorCandidatesScratch.Clear();
        var query = EntityQueryEnumerator<ZStairComponent, TransformComponent>();
        while (query.MoveNext(out var uid, out var stair, out var xform))
        {
            if (stair.IsUpper || !xform.Anchored || xform.MapID != cursorPos.MapId)
                continue;

            var stairWorldPos = _transform.GetWorldPosition(xform);
            var maxRange = MathF.Max(0.5f, stair.PortalPeekDepth) +
                           MathF.Abs(stair.PortalStartOffset) +
                           MathF.Max(0.25f, stair.PortalHalfWidth) + 2.5f;
            if (MathF.Abs(cursorPos.Position.X - stairWorldPos.X) > maxRange ||
                MathF.Abs(cursorPos.Position.Y - stairWorldPos.Y) > maxRange)
            {
                continue;
            }

            _cursorCandidatesScratch.Add((uid, stair));
        }

        if (_cursorCandidatesScratch.Count == 0)
            return false;

        Vector2 eyePos;
        if (viewerEyeWorldPos.HasValue)
        {
            eyePos = viewerEyeWorldPos.Value;
        }
        else
        {
            var firstUid = _cursorCandidatesScratch[0].Owner;
            var firstPos = _transform.GetWorldPosition(firstUid);
            var forwardGuess = GetStairAscentWorldDir(firstUid);
            eyePos = firstPos - forwardGuess * 1.5f;
        }

        BuildCompoundStairFrustums(_cursorCandidatesScratch, eyePos, _cursorFrustumsScratch);

        for (var i = 0; i < _cursorFrustumsScratch.Count; i++)
        {
            var frustum = _cursorFrustumsScratch[i];
            var rel = cursorPos.Position - frustum.OriginWorld;
            var along = Vector2.Dot(rel, frustum.ForwardWorld);
            var across = Vector2.Dot(rel, frustum.RightWorld);

            // Only remap onto Deck +1 past the stair portal mouth deadzone
            if (along < frustum.CursorMinAlong)
                continue;

            var effectiveHalfWidth = frustum.HalfWidth;
            if (frustum.TargetGridUid.IsValid() &&
                _gridQuery.TryComp(frustum.TargetGridUid, out var targetGrid) &&
                targetGrid.TileSize > 0f)
            {
                var maxAllowedHalf = ((frustum.StairCount - 1) * 0.5f + RayOriginTileHalfMargin) * targetGrid.TileSize;
                effectiveHalfWidth = MathF.Min(effectiveHalfWidth, maxAllowedHalf);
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

    /// <summary>
    /// Sweeps the world-space segment [<paramref name="startWorldPos"/>, <paramref name="endWorldPos"/>]
    /// on <paramref name="mapId"/> in <= <see cref="ProjectileSweepStepMeters"/> increments to find the first
    /// linked teleport stair crossed while moving along <paramref name="travelDir"/>.
    /// </summary>
    public bool TryFindTeleportStairAlongSegment(
        MapId mapId,
        Vector2 startWorldPos,
        Vector2 endWorldPos,
        Vector2 travelDir,
        EntityUid? ignoreStair,
        out Entity<ZStairComponent> stairEnt,
        out TransformComponent stairXform,
        out EntityUid pairedUid,
        out TransformComponent pairedXform,
        out Vector2 hitWorldPos,
        out float segmentFraction)
    {
        stairEnt = default;
        stairXform = default!;
        pairedUid = EntityUid.Invalid;
        pairedXform = default!;
        hitWorldPos = endWorldPos;
        segmentFraction = 1f;

        if (mapId == MapId.Nullspace || Count<ZStairComponent>() == 0)
            return false;

        var delta = endWorldPos - startWorldPos;
        var dist = delta.Length();
        var steps = dist > 1e-4f ? Math.Max(1, (int) MathF.Ceiling(dist / ProjectileSweepStepMeters)) : 1;

        for (var i = 0; i <= steps; i++)
        {
            var t = (float) i / steps;
            var probe = startWorldPos + delta * t;

            if (!TryFindLinkedTeleportStairAtWorldPos(mapId, probe, travelDir, ignoreStair, out stairEnt, out stairXform, out pairedUid, out pairedXform))
                continue;

            hitWorldPos = probe;
            segmentFraction = t;
            return true;
        }

        return false;
    }

    private bool TryFindLinkedTeleportStairAtWorldPos(
        MapId mapId,
        Vector2 worldPos,
        Vector2 travelDir,
        EntityUid? ignoreStair,
        out Entity<ZStairComponent> stairEnt,
        out TransformComponent stairXform,
        out EntityUid pairedUid,
        out TransformComponent pairedXform)
    {
        stairEnt = default;
        stairXform = default!;
        pairedUid = EntityUid.Invalid;
        pairedXform = default!;

        if (!_map.TryFindGridAt(mapId, worldPos, out var gridUid, out var grid))
            return false;

        var tile = _map.WorldToTile(gridUid, grid, worldPos);
        var anchored = _map.GetAnchoredEntitiesEnumerator(gridUid, grid, tile);
        while (anchored.MoveNext(out var candidate))
        {
            if (candidate.Value == ignoreStair)
                continue;

            if (!_stairQuery.TryComp(candidate.Value, out var stair) || !stair.IsTeleportTile)
                continue;

            if (!_xformQuery.TryComp(candidate.Value, out var xform) || !xform.Anchored)
                continue;

            if (stair.PairedStair is not { Valid: true } paired ||
                TerminatingOrDeleted(paired) ||
                !_xformQuery.TryComp(paired, out var pXform) ||
                pXform.MapID == MapId.Nullspace ||
                pXform.MapID == mapId)
            {
                continue;
            }

            var pointingDir = GetStairPointingWorldDir((candidate.Value, stair));
            if (Vector2.Dot(travelDir, pointingDir) <= ProjectileDirDotThreshold)
                continue;

            stairEnt = (candidate.Value, stair);
            stairXform = xform;
            pairedUid = paired;
            pairedXform = pXform;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Computes the destination world position and paired stair mouth entry position when a projectile
    /// teleports across a linked stair pair, keeping 1:1 world alignment past the shared seam.
    /// </summary>
    public void ComputeStairProjectileTransition(
        Entity<ZStairComponent> stairEnt,
        TransformComponent stairXform,
        TransformComponent pairedXform,
        Vector2 curWorldPos,
        out Vector2 destWorldPos,
        out Vector2 pairedMouthWorldPos)
    {
        var pointingDir = GetStairPointingWorldDir(stairEnt);
        var perp = new Vector2(-pointingDir.Y, pointingDir.X);
        var stairWorldPos = _transform.GetWorldPosition(stairXform);
        var pairedWorldPos = _transform.GetWorldPosition(pairedXform);

        var rel = curWorldPos - stairWorldPos;
        var along = Vector2.Dot(rel, pointingDir);
        var lateral = Math.Clamp(Vector2.Dot(rel, perp), -0.45f, 0.45f);

        pairedMouthWorldPos = pairedWorldPos + pointingDir * StairPairedMouthInset + perp * lateral;
        var overshoot = MathF.Max(0f, along - StairSeamAdvanceOffset);
        destWorldPos = pairedMouthWorldPos + pointingDir * overshoot;
    }

    /// <summary>
    /// Re-anchors an <see cref="OxydProjectileComponent"/>'s 3D Z trajectory cleanly onto
    /// <paramref name="destMapId"/> after crossing a staircase so it flies level at the aimed limb height
    /// instead of pitching into the destination deck's ceiling or floor.
    /// </summary>
    public void ReanchorOxydProjectileZOnDeck(
        OxydProjectileComponent oxydProj,
        MapId destMapId,
        Vector2 destWorldPos)
    {
        if (!oxydProj.HasZTrajectory)
            return;

        var destDepth = _zLevels.GetDepth(destMapId);
        float targetLocalZ;

        if (oxydProj.aimedPosition.MapId == destMapId)
        {
            var aimDist = Vector2.Distance(oxydProj.OriginWorldPos, oxydProj.aimedPosition.Position);
            var aimedWorldZ = oxydProj.OriginZ + oxydProj.ZDeltaPerMeter * MathF.Max(0f, aimDist);
            targetLocalZ = Math.Clamp(aimedWorldZ - MathF.Floor(aimedWorldZ), 0.08f, 0.85f);
        }
        else
        {
            targetLocalZ = oxydProj.TargetLimb switch
            {
                Limbs.OxydLimb.Head or Limbs.OxydLimb.Eyes => 0.68f,
                Limbs.OxydLimb.Mouth => 0.62f,
                Limbs.OxydLimb.Groin => 0.34f,
                Limbs.OxydLimb.LeftLeg or Limbs.OxydLimb.RightLeg => 0.18f,
                _ => 0.52f,
            };
        }

        oxydProj.OriginZ = destDepth + targetLocalZ;
        oxydProj.CurrentZ = oxydProj.OriginZ;
        oxydProj.ZDeltaPerMeter = 0f;
        oxydProj.OriginWorldPos = destWorldPos;
        oxydProj.DistanceTraveled = 0f;
    }

    private static float SmoothStep(float edge0, float edge1, float x)
    {
        if (MathF.Abs(edge1 - edge0) <= 1e-6f)
            return x >= edge1 ? 1f : 0f;

        var t = Math.Clamp((x - edge0) / (edge1 - edge0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }
}
