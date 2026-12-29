using System.Numerics;
using Content.Shared._Oxyd.ZLevels.Components;
using Content.Shared._Oxyd.ZLevels.Systems;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;

namespace Content.Shared._Oxyd.Visibility;

/// <summary>
/// General-purpose shared 2D &amp; multi-Z tile visibility system backed by <see cref="ZOpeningCacheComponent"/>.
/// Computes and caches the exact set of tiles visible from an observer's position (usable by Z-level aperture
/// culling, Look-Up view-angle occlusion, sanity/perception mechanics, and overlays).
/// </summary>
public sealed partial class TileVisibilitySystem : EntitySystem
{
    // 1. EntitySystem dependencies
    [Dependency] private SharedMapSystem _map = default!;
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private SharedZLevelsSystem _zLevels = default!;
    [Dependency] private ZOpeningCacheSystem _openingCache = default!;

    // 2. EntityQuery dependencies
    [Dependency] private EntityQuery<MapGridComponent> _gridQuery = default!;

    // 4. Constant values
    public const int MaxShadowcastRadius = 36;
    private const int ScratchGridSide = (MaxShadowcastRadius + 1) * 2 + 1;
    private const float EdgePeekMargin = 0.28f;

    /// <summary>
    /// Normalized 3D Look-Up geometry constants (deck height = 1.0 tile):
    /// eye sits at Z = 0.40 on Deck 0, ceiling slab occupies Z in [0.90, 1.10],
    /// and upper-deck features (floor, furniture, walls, mobs) occupy Z in [1.10, 1.40].
    /// Along any sightline, an open ceiling interval [r_near, r_far] admits upward ray slopes
    /// s in [s_min, s_max] where s_min = (Z_top - Z_eye) / r_far and s_max = (Z_bot - Z_eye) / r_near.
    /// Evaluating visibility across the full vertical target band [Z_top, Z_target_max] guarantees:
    /// - strict monotonicity along every ray past an opening (visible tiles always form one contiguous
    ///   span starting at the opening edge, never skipping an intermediate tile to illuminate a further one);
    /// - standing close to an overhang edge blocks tiles behind the lip;
    /// - stepping back to a more obtuse view angle progressively reveals deeper upper-deck tiles;
    /// - ceiling slab thickness cleanly closes off grazing rays through distant 1-tile pinholes.
    /// </summary>
    public const float LookUpEyeHeightZ = 0.40f;
    public const float LookUpCeilingSlabBottomZ = 0.90f;
    public const float LookUpCeilingSlabTopZ = 1.10f;
    public const float LookUpTargetHeightZ = 1.40f;
    public const float LookUpCeilingCrossMinT = (LookUpCeilingSlabBottomZ - LookUpEyeHeightZ) / (LookUpTargetHeightZ - LookUpEyeHeightZ);
    public const float LookUpCeilingCrossMaxT = (LookUpCeilingSlabTopZ - LookUpEyeHeightZ) / (LookUpTargetHeightZ - LookUpEyeHeightZ);

    private const float LookUpFullApertureRatio = 0.25f;
    private const float LookUpFullHeightClearance = 0.35f;
    private const float LookUpVisibleThreshold = 0.05f;
    private const float LookUpMinOutputWeight = 0.01f;

    private static readonly Vector2[] SubTileSampleOffsets =
    {
        new(0.25f, 0.25f),
        new(0.75f, 0.25f),
        new(0.25f, 0.75f),
        new(0.75f, 0.75f),
    };

    private static readonly (int XX, int XY, int YX, int YY)[] Octants =
    {
        (1, 0, 0, 1),
        (0, 1, 1, 0),
        (0, -1, 1, 0),
        (-1, 0, 0, 1),
        (-1, 0, 0, -1),
        (0, -1, -1, 0),
        (0, 1, -1, 0),
        (1, 0, 0, -1),
    };

    // 5. Variables and fields
    private readonly Stack<(int Row, float MinSlope, float MaxSlope)> _shadowStack = new(64);
    private readonly bool[] _visitedScratch = new bool[ScratchGridSide * ScratchGridSide];

    // Cached 2D visible-tile query (shared across Z-levels, Look-Up, sanity, etc. within the same state)
    private EntityUid _cachedGridUid;
    private Vector2i _cachedEyeTile;
    private int _cachedNearEdgeMask;
    private Box2i _cachedClamp;
    private int _cachedRadius;
    private int _cachedRevision = -1;
    private readonly List<Vector2i> _cachedVisibleTiles = new(512);
    private readonly HashSet<Vector2i> _cachedVisibleTileSet = new(512);

    // 6. Overrides
    public override void Shutdown()
    {
        base.Shutdown();
        InvalidateCache();
        _shadowStack.Clear();
    }

    // 7. Methods
    public void InvalidateCache()
    {
        _cachedGridUid = EntityUid.Invalid;
        _cachedRevision = -1;
        _cachedVisibleTiles.Clear();
        _cachedVisibleTileSet.Clear();
    }

    /// <summary>
    /// Computes the edge-peek bitmask for a continuous grid-local tile position so standing near a doorway/corner
    /// edge seeds adjacent non-occluded cardinal tiles without popping.
    /// </summary>
    public static int ComputeNearEdgeMask(float tileCoordX, float tileCoordY, Vector2i eyeTile)
    {
        var fx = tileCoordX - eyeTile.X;
        var fy = tileCoordY - eyeTile.Y;
        var mask = 0;
        if (fx < EdgePeekMargin) mask |= 1;
        else if (fx > 1f - EdgePeekMargin) mask |= 2;
        if (fy < EdgePeekMargin) mask |= 4;
        else if (fy > 1f - EdgePeekMargin) mask |= 8;
        return mask;
    }

    /// <summary>
    /// Returns a read-only cached list of ALL 2D-visible tiles on <paramref name="gridUid"/> inside
    /// <paramref name="localTileClamp"/> from <paramref name="eyeTile"/>.
    /// </summary>
    public IReadOnlyList<Vector2i> GetVisibleTiles(
        EntityUid gridUid,
        ZOpeningCacheComponent cache,
        Vector2i eyeTile,
        int nearEdgeMask,
        int radius,
        Box2i localTileClamp)
    {
        EnsureVisibleTilesCached(gridUid, cache, eyeTile, nearEdgeMask, radius, localTileClamp);
        return _cachedVisibleTiles;
    }

    /// <summary>
    /// Returns a read-only cached set of ALL 2D-visible tiles on <paramref name="gridUid"/> inside
    /// <paramref name="localTileClamp"/> from <paramref name="eyeTile"/> for O(1) membership tests.
    /// </summary>
    public IReadOnlySet<Vector2i> GetVisibleTileSet(
        EntityUid gridUid,
        ZOpeningCacheComponent cache,
        Vector2i eyeTile,
        int nearEdgeMask,
        int radius,
        Box2i localTileClamp)
    {
        EnsureVisibleTilesCached(gridUid, cache, eyeTile, nearEdgeMask, radius, localTileClamp);
        return _cachedVisibleTileSet;
    }

    /// <summary>
    /// High-level helper for gameplay systems (sanity, perception, AI, UI): populates <paramref name="visibleTiles"/>
    /// with every tile visible to an observer at <paramref name="eyeWorldPos"/> within <paramref name="radiusTiles"/>.
    /// </summary>
    public bool TryGetVisibleTilesInRadius(
        MapId mapId,
        Vector2 eyeWorldPos,
        int radiusTiles,
        List<Vector2i> visibleTiles,
        out EntityUid gridUid)
    {
        visibleTiles.Clear();
        gridUid = EntityUid.Invalid;

        if (!_map.TryFindGridAt(mapId, eyeWorldPos, out gridUid, out var grid) || grid.TileSize <= 0f)
            return false;

        var cache = _openingCache.EnsureCache(gridUid, grid);
        var invMatrix = _transform.GetInvWorldMatrix(gridUid);
        var eyeLocal = Vector2.Transform(eyeWorldPos, invMatrix);
        var tileCoordX = eyeLocal.X / grid.TileSize;
        var tileCoordY = eyeLocal.Y / grid.TileSize;
        var eyeTile = new Vector2i((int) MathF.Floor(tileCoordX), (int) MathF.Floor(tileCoordY));
        var nearEdgeMask = ComputeNearEdgeMask(tileCoordX, tileCoordY, eyeTile);
        var clampedRadius = Math.Clamp(radiusTiles, 1, MaxShadowcastRadius);
        var clamp = new Box2i(
            eyeTile.X - clampedRadius,
            eyeTile.Y - clampedRadius,
            eyeTile.X + clampedRadius + 1,
            eyeTile.Y + clampedRadius + 1);

        var cached = GetVisibleTiles(gridUid, cache, eyeTile, nearEdgeMask, clampedRadius, clamp);
        for (var i = 0; i < cached.Count; i++)
        {
            visibleTiles.Add(cached[i]);
        }

        return true;
    }

    private void EnsureVisibleTilesCached(
        EntityUid gridUid,
        ZOpeningCacheComponent cache,
        Vector2i eyeTile,
        int nearEdgeMask,
        int radius,
        Box2i localTileClamp)
    {
        var clampedRadius = Math.Clamp(radius, 1, MaxShadowcastRadius);
        if (_cachedGridUid == gridUid &&
            _cachedEyeTile == eyeTile &&
            _cachedNearEdgeMask == nearEdgeMask &&
            _cachedClamp == localTileClamp &&
            _cachedRadius == clampedRadius &&
            _cachedRevision == cache.Revision)
        {
            return;
        }

        ComputeVisibleTilesOnGrid(cache, eyeTile, nearEdgeMask, clampedRadius, localTileClamp, _cachedVisibleTiles);

        _cachedVisibleTileSet.Clear();
        for (var i = 0; i < _cachedVisibleTiles.Count; i++)
        {
            _cachedVisibleTileSet.Add(_cachedVisibleTiles[i]);
        }

        _cachedGridUid = gridUid;
        _cachedEyeTile = eyeTile;
        _cachedNearEdgeMask = nearEdgeMask;
        _cachedClamp = localTileClamp;
        _cachedRadius = clampedRadius;
        _cachedRevision = cache.Revision;
    }

    /// <summary>
    /// Runs permissive 8-octant recursive shadowcasting over <paramref name="cache"/>'s <c>OccluderMask</c>,
    /// returning all visible tiles in <paramref name="clamp"/> without filtering by tile openness.
    /// </summary>
    public void ComputeVisibleTilesOnGrid(
        ZOpeningCacheComponent cache,
        Vector2i eyeTile,
        int nearEdgeMask,
        int radius,
        Box2i clamp,
        List<Vector2i> results)
    {
        results.Clear();

        var clampedRadius = Math.Clamp(radius, 1, MaxShadowcastRadius);
        var arrayRadius = clampedRadius + 1;
        var side = arrayRadius * 2 + 1;
        Array.Clear(_visitedScratch, 0, side * side);

        void VisitTile(Vector2i tile)
        {
            if (tile.X < clamp.Left || tile.X >= clamp.Right || tile.Y < clamp.Bottom || tile.Y >= clamp.Top)
                return;

            var dx = tile.X - eyeTile.X;
            var dy = tile.Y - eyeTile.Y;
            if (Math.Abs(dx) > arrayRadius || Math.Abs(dy) > arrayRadius)
                return;

            var idx = (dy + arrayRadius) * side + (dx + arrayRadius);
            if (_visitedScratch[idx])
                return;

            _visitedScratch[idx] = true;
            results.Add(tile);
        }

        void ShadowcastFrom(Vector2i origin, int castRadius)
        {
            VisitTile(origin);

            for (var oct = 0; oct < Octants.Length; oct++)
            {
                var (xx, xy, yx, yy) = Octants[oct];
                _shadowStack.Clear();
                _shadowStack.Push((1, 0f, 1f));

                while (_shadowStack.Count > 0)
                {
                    var (row, minSlope, maxSlope) = _shadowStack.Pop();
                    if (row > castRadius || minSlope > maxSlope)
                        continue;

                    var prevBlocked = false;
                    var nextMinSlope = minSlope;

                    var startCol = (int) MathF.Floor(row * minSlope + 0.5f);
                    var endCol = (int) MathF.Ceiling(row * maxSlope - 0.5f);
                    for (var col = startCol; col <= endCol; col++)
                    {
                        if (col > row)
                            break;

                        var tile = new Vector2i(
                            origin.X + col * xx + row * xy,
                            origin.Y + col * yx + row * yy);

                        var leftSlope = (col - 0.5f) / (row + 0.5f);
                        var rightSlope = (col + 0.5f) / (row - 0.5f);

                        if (rightSlope < minSlope)
                            continue;
                        if (leftSlope > maxSlope)
                            break;

                        VisitTile(tile);

                        if (ZOpeningCacheSystem.IsTileOccluded(cache, tile))
                        {
                            // Permissive wall slopes so single pillars/doorframes never over-occlude continuous FOV
                            var blockLeft = (col - 0.5f) / MathF.Max(0.5f, row - 0.5f);
                            var blockRight = (col + 0.5f) / (row + 0.5f);
                            if (!prevBlocked)
                            {
                                var gapMax = MathF.Min(maxSlope, blockLeft);
                                if (gapMax >= nextMinSlope)
                                    _shadowStack.Push((row + 1, nextMinSlope, gapMax));
                            }

                            prevBlocked = true;
                            nextMinSlope = MathF.Max(nextMinSlope, blockRight);
                        }
                        else
                        {
                            prevBlocked = false;
                        }
                    }

                    if (!prevBlocked && nextMinSlope <= maxSlope)
                        _shadowStack.Push((row + 1, nextMinSlope, maxSlope));
                }
            }
        }

        ShadowcastFrom(eyeTile, clampedRadius);

        // Seed immediate non-occluded cardinal neighbors when eye stands near a tile edge so doorway corner peeks never pop.
        if ((nearEdgeMask & 1) != 0)
        {
            var west = new Vector2i(eyeTile.X - 1, eyeTile.Y);
            if (!ZOpeningCacheSystem.IsTileOccluded(cache, west))
                ShadowcastFrom(west, clampedRadius);
        }
        else if ((nearEdgeMask & 2) != 0)
        {
            var east = new Vector2i(eyeTile.X + 1, eyeTile.Y);
            if (!ZOpeningCacheSystem.IsTileOccluded(cache, east))
                ShadowcastFrom(east, clampedRadius);
        }

        if ((nearEdgeMask & 4) != 0)
        {
            var south = new Vector2i(eyeTile.X, eyeTile.Y - 1);
            if (!ZOpeningCacheSystem.IsTileOccluded(cache, south))
                ShadowcastFrom(south, clampedRadius);
        }
        else if ((nearEdgeMask & 8) != 0)
        {
            var north = new Vector2i(eyeTile.X, eyeTile.Y + 1);
            if (!ZOpeningCacheSystem.IsTileOccluded(cache, north))
                ShadowcastFrom(north, clampedRadius);
        }
    }

    /// <summary>
    /// Exact Amanatides-Woo grid DDA 2D line-of-sight check in tile coordinates over <paramref name="cache"/>'s
    /// <c>OccluderMask</c>. Optionally ignores the starting tile and/or the final target tile (so front faces of
    /// walls remain visible while tiles behind walls are blocked).
    /// </summary>
    public static bool HasLineOfSightTileCoords(
        ZOpeningCacheComponent? cache,
        Vector2 fromTilePos,
        Vector2 toTilePos,
        bool ignoreStartTile = true,
        bool ignoreEndTile = true)
    {
        if (cache == null)
            return true;

        var startTile = new Vector2i((int) MathF.Floor(fromTilePos.X), (int) MathF.Floor(fromTilePos.Y));
        var endTile = new Vector2i((int) MathF.Floor(toTilePos.X), (int) MathF.Floor(toTilePos.Y));

        if (startTile == endTile)
            return ignoreStartTile || ignoreEndTile || !ZOpeningCacheSystem.IsTileOccluded(cache, startTile);

        var delta = toTilePos - fromTilePos;
        var stepX = delta.X > 0f ? 1 : (delta.X < 0f ? -1 : 0);
        var stepY = delta.Y > 0f ? 1 : (delta.Y < 0f ? -1 : 0);

        var tDeltaX = stepX != 0 ? MathF.Abs(1f / delta.X) : float.PositiveInfinity;
        var tDeltaY = stepY != 0 ? MathF.Abs(1f / delta.Y) : float.PositiveInfinity;

        var nextBoundaryX = stepX > 0 ? startTile.X + 1f : startTile.X;
        var nextBoundaryY = stepY > 0 ? startTile.Y + 1f : startTile.Y;

        var tMaxX = stepX != 0 ? MathF.Abs((nextBoundaryX - fromTilePos.X) / delta.X) : float.PositiveInfinity;
        var tMaxY = stepY != 0 ? MathF.Abs((nextBoundaryY - fromTilePos.Y) / delta.Y) : float.PositiveInfinity;

        var x = startTile.X;
        var y = startTile.Y;

        if (!ignoreStartTile && ZOpeningCacheSystem.IsTileOccluded(cache, startTile))
            return false;

        var maxSteps = Math.Abs(endTile.X - startTile.X) + Math.Abs(endTile.Y - startTile.Y) + 2;
        for (var i = 0; i < maxSteps; i++)
        {
            if (x == endTile.X && y == endTile.Y)
                return true;

            if (tMaxX < tMaxY)
            {
                x += stepX;
                tMaxX += tDeltaX;
            }
            else if (tMaxY < tMaxX)
            {
                y += stepY;
                tMaxY += tDeltaY;
            }
            else
            {
                // Exact corner crossing: block only if BOTH orthogonal flanking tiles are occluded (prevents corner leaks)
                var occX = ZOpeningCacheSystem.IsTileOccluded(cache, new Vector2i(x + stepX, y));
                var occY = ZOpeningCacheSystem.IsTileOccluded(cache, new Vector2i(x, y + stepY));
                if (occX && occY)
                    return false;

                x += stepX;
                y += stepY;
                tMaxX += tDeltaX;
                tMaxY += tDeltaY;
            }

            var cur = new Vector2i(x, y);
            if (cur == endTile)
                return ignoreEndTile || !ZOpeningCacheSystem.IsTileOccluded(cache, cur);

            if (ZOpeningCacheSystem.IsTileOccluded(cache, cur))
                return false;
        }

        return true;
    }

    /// <summary>
    /// Evaluates continuous visibility in <c>[0..1]</c> for a solid Deck <c>+1</c> target at horizontal
    /// distance <paramref name="targetDist"/> viewed through a single contiguous open ceiling interval
    /// <c>[rNear, rFar]</c> along the sightline.
    /// Both the aperture factor (constant in <paramref name="targetDist"/>) and the vertical clearance factor
    /// (linearly decreasing in <paramref name="targetDist"/>) ensure visibility is monotonically non-increasing
    /// past <paramref name="rFar"/>, eliminating detached visible islands beyond 1-tile openings.
    /// </summary>
    private static float EvaluateCeilingOpeningVisibility(float rNear, float rFar, float targetDist)
    {
        if (rFar <= 1e-5f)
            return 0f;

        const float eyeToBot = LookUpCeilingSlabBottomZ - LookUpEyeHeightZ;
        const float eyeToTop = LookUpCeilingSlabTopZ - LookUpEyeHeightZ;
        const float targetBand = LookUpTargetHeightZ - LookUpCeilingSlabTopZ;

        var sMin = eyeToTop / rFar;

        float apertureFactor;
        if (rNear <= 1e-5f)
        {
            apertureFactor = 1f;
        }
        else
        {
            var sMax = eyeToBot / rNear;
            if (sMax <= sMin)
                return 0f;

            var apertureRatio = (sMax - sMin) / sMin;
            apertureFactor = MathF.Min(1f, apertureRatio / LookUpFullApertureRatio);
        }

        if (targetDist <= rFar)
            return apertureFactor;

        var zMin = LookUpEyeHeightZ + sMin * targetDist;
        if (zMin >= LookUpTargetHeightZ)
            return 0f;

        var heightClearance = (LookUpTargetHeightZ - zMin) / targetBand;
        var heightFactor = MathF.Min(1f, heightClearance / LookUpFullHeightClearance);

        return apertureFactor * heightFactor;
    }

    /// <summary>
    /// Evaluates continuous Look-Up visibility in <c>[0..1]</c> for a single Deck <c>+1</c> target point
    /// <paramref name="targetPos"/> inside <paramref name="targetTile"/> as seen by a normal player looking up
    /// from <paramref name="eyeTilePos"/> on Deck <c>0</c>.
    /// </summary>
    private static float EvaluateLookUpPointVisibility(
        ZOpeningCacheComponent? lowerCache,
        ZOpeningCacheComponent? upperCache,
        Vector2 eyeTilePos,
        Vector2i targetTile,
        Vector2 targetPos,
        bool targetIsOpen,
        IReadOnlySet<Vector2i>? deck0VisibleSet)
    {
        // Case 1: Target tile on Deck +1 is itself an open/transparent ceiling tile (OpenSpace, FloorGlass, Lattice,
        // StairwellOpen, or exterior space). Strictly requires exact Deck 0 2D LOS (solid Deck 0 walls block both
        // their own tile and every open/space tile behind them).
        if (targetIsOpen)
        {
            if (lowerCache == null)
                return 1f;

            if (ZOpeningCacheSystem.IsTileOccluded(lowerCache, targetTile))
                return 0f;

            if (deck0VisibleSet != null && !deck0VisibleSet.Contains(targetTile))
                return 0f;

            return HasLineOfSightTileCoords(lowerCache, eyeTilePos, targetPos, ignoreStartTile: true, ignoreEndTile: false)
                ? 1f
                : 0f;
        }

        // Case 2: Target tile on Deck +1 has a solid floor/roof.
        // Trace a single exact Amanatides-Woo DDA from eyeTilePos to targetPos, collecting every contiguous
        // open ceiling span reachable on Deck 0 before hitting any Deck 0 wall, evaluating its 3D slab-clearance
        // visibility against the vertical target band [LookUpCeilingSlabTopZ, LookUpTargetHeightZ], and enforcing
        // Deck +1 wall occlusion on all intermediate tiles between the opening and targetTile.
        var rayVec = targetPos - eyeTilePos;
        var totalDistSq = rayVec.LengthSquared();
        if (totalDistSq < 1e-6f)
            return 0f; // Directly overhead solid roof -> blocked!

        var startTile = new Vector2i((int) MathF.Floor(eyeTilePos.X), (int) MathF.Floor(eyeTilePos.Y));
        var endTile = new Vector2i((int) MathF.Floor(targetPos.X), (int) MathF.Floor(targetPos.Y));
        if (startTile == endTile)
            return 0f; // Standing directly beneath the same solid roof tile -> blocked!

        var totalDist = MathF.Sqrt(totalDistSq);
        var stepX = rayVec.X > 0f ? 1 : (rayVec.X < 0f ? -1 : 0);
        var stepY = rayVec.Y > 0f ? 1 : (rayVec.Y < 0f ? -1 : 0);

        var tDeltaX = stepX != 0 ? MathF.Abs(1f / rayVec.X) : float.PositiveInfinity;
        var tDeltaY = stepY != 0 ? MathF.Abs(1f / rayVec.Y) : float.PositiveInfinity;

        var nextBoundaryX = stepX > 0 ? startTile.X + 1f : startTile.X;
        var nextBoundaryY = stepY > 0 ? startTile.Y + 1f : startTile.Y;

        var tMaxX = stepX != 0 ? MathF.Abs((nextBoundaryX - eyeTilePos.X) / rayVec.X) : float.PositiveInfinity;
        var tMaxY = stepY != 0 ? MathF.Abs((nextBoundaryY - eyeTilePos.Y) / rayVec.Y) : float.PositiveInfinity;

        var x = startTile.X;
        var y = startTile.Y;
        var tCur = 0f;

        var deck0Blocked = false;
        var inOpenSpan = false;
        var spanStartT = 0f;
        var spanEndT = 0f;
        var bestVis = 0f;

        var maxSteps = Math.Abs(endTile.X - startTile.X) + Math.Abs(endTile.Y - startTile.Y) + 2;
        for (var i = 0; i < maxSteps; i++)
        {
            var cur = new Vector2i(x, y);
            if (cur == endTile)
            {
                if (inOpenSpan && spanEndT > spanStartT + 1e-5f)
                {
                    var vis = EvaluateCeilingOpeningVisibility(spanStartT * totalDist, spanEndT * totalDist, totalDist);
                    if (vis > bestVis)
                        bestVis = vis;
                }

                break;
            }

            var tNext = MathF.Min(MathF.Min(tMaxX, tMaxY), 1f);
            var isStart = i == 0;
            var lowerOccluded = !isStart && lowerCache != null && ZOpeningCacheSystem.IsTileOccluded(lowerCache, cur);
            var upperOccluded = ZOpeningCacheSystem.IsTileOccluded(upperCache!, cur);
            var isOpen = ZOpeningCacheSystem.IsTileOpenDownward(upperCache!, cur);

            if (lowerOccluded)
                deck0Blocked = true;

            if (upperOccluded)
            {
                // Intermediate Deck +1 wall blocks all rays that already emerged onto Deck +1 from earlier openings
                inOpenSpan = false;
                bestVis = 0f;
                if (deck0Blocked)
                    return 0f;
            }
            else if (isOpen && !deck0Blocked)
            {
                // Valid Deck 0-reachable open ceiling tile: extend or start current open span
                if (!inOpenSpan)
                {
                    inOpenSpan = true;
                    spanStartT = tCur;
                }

                spanEndT = tNext;
            }
            else
            {
                // Close any active open ceiling span before entering solid roof (or a Deck 0-blocked tile)
                if (inOpenSpan)
                {
                    if (spanEndT > spanStartT + 1e-5f)
                    {
                        var vis = EvaluateCeilingOpeningVisibility(spanStartT * totalDist, spanEndT * totalDist, totalDist);
                        if (vis > bestVis)
                            bestVis = vis;
                    }

                    inOpenSpan = false;
                }

                // Never jump over a Deck 0-blocked open tile (which Case 1 masks dark) to light solid tiles behind it
                if (isOpen && deck0Blocked)
                    return 0f;

                if (deck0Blocked && bestVis <= 0f)
                    return 0f;
            }

            if (tNext >= 1f)
                break;

            // Advance DDA to next tile, enforcing corner seals on exact vertex crossings
            if (MathF.Abs(tMaxX - tMaxY) < 1e-6f)
            {
                var flankX = new Vector2i(x + stepX, y);
                var flankY = new Vector2i(x, y + stepY);

                if (lowerCache != null &&
                    ZOpeningCacheSystem.IsTileOccluded(lowerCache, flankX) &&
                    ZOpeningCacheSystem.IsTileOccluded(lowerCache, flankY))
                {
                    if (inOpenSpan)
                    {
                        if (spanEndT > spanStartT + 1e-5f)
                        {
                            var vis = EvaluateCeilingOpeningVisibility(spanStartT * totalDist, spanEndT * totalDist, totalDist);
                            if (vis > bestVis)
                                bestVis = vis;
                        }

                        inOpenSpan = false;
                    }

                    deck0Blocked = true;
                    if (bestVis <= 0f)
                        return 0f;
                }

                if (ZOpeningCacheSystem.IsTileOccluded(upperCache!, flankX) &&
                    ZOpeningCacheSystem.IsTileOccluded(upperCache!, flankY))
                {
                    inOpenSpan = false;
                    bestVis = 0f;
                    if (deck0Blocked)
                        return 0f;
                }

                // Prevent checkerboard diagonal openings touching only at a 0-width corner vertex from merging
                if (inOpenSpan &&
                    !ZOpeningCacheSystem.IsTileOpenDownward(upperCache!, flankX) &&
                    !ZOpeningCacheSystem.IsTileOpenDownward(upperCache!, flankY))
                {
                    if (spanEndT > spanStartT + 1e-5f)
                    {
                        var vis = EvaluateCeilingOpeningVisibility(spanStartT * totalDist, spanEndT * totalDist, totalDist);
                        if (vis > bestVis)
                            bestVis = vis;
                    }

                    inOpenSpan = false;
                }

                x += stepX;
                y += stepY;
                tCur = tNext;
                tMaxX += tDeltaX;
                tMaxY += tDeltaY;
            }
            else if (tMaxX < tMaxY)
            {
                x += stepX;
                tCur = tMaxX;
                tMaxX += tDeltaX;
            }
            else
            {
                y += stepY;
                tCur = tMaxY;
                tMaxY += tDeltaY;
            }
        }

        return bestVis;
    }

    /// <summary>
    /// Evaluates whether tile <paramref name="targetTile"/> on Deck <c>+1</c> is physically visible to a normal
    /// player looking up from continuous tile-space position <paramref name="eyeTilePos"/> on Deck <c>0</c>.
    /// Takes into account:
    /// <list type="bullet">
    ///   <item>Deck <c>0</c> 2D walls/occluders (<paramref name="lowerCache"/>).</item>
    ///   <item>Deck <c>+1</c> roof/floor blockage vs open/transparent tiles (<paramref name="upperCache"/>).</item>
    ///   <item>3D view-angle geometry: looking straight up under a solid roof blocks it, nearby open tiles remain visible,
    ///         standing close to an overhang blocks upper-deck tiles behind the lip, stepping back to a more obtuse
    ///         viewing angle reveals deeper tiles contiguously from the opening edge, and slab thickness prevents
    ///         grazing leaks through distant 1-tile pinholes.</item>
    ///   <item>Deck <c>+1</c> walls/occluders blocking sightlines once the ray emerges above the ceiling plane.</item>
    /// </list>
    /// </summary>
    public static bool IsLookUpTileVisible(
        ZOpeningCacheComponent? lowerCache,
        ZOpeningCacheComponent? upperCache,
        Vector2 eyeTilePos,
        Vector2i targetTile,
        IReadOnlySet<Vector2i>? deck0VisibleSet = null)
    {
        var targetCenter = new Vector2(targetTile.X + 0.5f, targetTile.Y + 0.5f);
        var targetIsOpen = upperCache == null || ZOpeningCacheSystem.IsTileOpenDownward(upperCache, targetTile);
        return EvaluateLookUpPointVisibility(lowerCache, upperCache, eyeTilePos, targetTile, targetCenter, targetIsOpen, deck0VisibleSet) >= LookUpVisibleThreshold;
    }

    /// <summary>
    /// Evaluates continuous sub-tile Look-Up visibility in <c>[0..1]</c> for <paramref name="targetTile"/>
    /// using a 2x2 sub-tile sample grid so overhang boundaries, stairwell openings, and doorway corners
    /// transition smoothly as the player moves instead of popping one full tile at a time.
    /// </summary>
    public static float ComputeLookUpTileVisibility(
        ZOpeningCacheComponent? lowerCache,
        ZOpeningCacheComponent? upperCache,
        Vector2 eyeTilePos,
        Vector2i targetTile,
        IReadOnlySet<Vector2i>? deck0VisibleSet = null)
    {
        var targetIsOpen = upperCache == null || ZOpeningCacheSystem.IsTileOpenDownward(upperCache, targetTile);
        if (targetIsOpen)
        {
            if (lowerCache == null)
                return 1f;

            if (ZOpeningCacheSystem.IsTileOccluded(lowerCache, targetTile))
                return 0f;

            if (deck0VisibleSet != null && !deck0VisibleSet.Contains(targetTile))
                return 0f;
        }

        var sum = 0f;
        var baseX = (float) targetTile.X;
        var baseY = (float) targetTile.Y;
        for (var i = 0; i < SubTileSampleOffsets.Length; i++)
        {
            var offset = SubTileSampleOffsets[i];
            var samplePos = new Vector2(baseX + offset.X, baseY + offset.Y);
            sum += EvaluateLookUpPointVisibility(lowerCache, upperCache, eyeTilePos, targetTile, samplePos, targetIsOpen, deck0VisibleSet);
        }

        var avg = sum * 0.25f;
        return avg < LookUpMinOutputWeight ? 0f : avg;
    }

    /// <summary>
    /// Computes the full set of visible and occluded Deck <c>+1</c> tiles inside <paramref name="tileBounds"/>
    /// for a normal player looking up from <paramref name="eyeTilePos"/> on Deck <c>0</c>.
    /// </summary>
    public void ComputeLookUpVisibility(
        EntityUid? lowerGridUid,
        ZOpeningCacheComponent? lowerCache,
        ZOpeningCacheComponent? upperCache,
        Vector2 eyeTilePos,
        Box2i tileBounds,
        List<Vector2i> visibleTiles,
        List<Vector2i>? occludedTiles = null)
    {
        visibleTiles.Clear();
        occludedTiles?.Clear();

        var deck0VisibleSet = ResolveDeck0VisibleSet(lowerGridUid, lowerCache, eyeTilePos, tileBounds);

        for (var ty = tileBounds.Bottom; ty < tileBounds.Top; ty++)
        {
            for (var tx = tileBounds.Left; tx < tileBounds.Right; tx++)
            {
                var tile = new Vector2i(tx, ty);
                if (IsLookUpTileVisible(lowerCache, upperCache, eyeTilePos, tile, deck0VisibleSet))
                {
                    visibleTiles.Add(tile);
                }
                else
                {
                    occludedTiles?.Add(tile);
                }
            }
        }
    }

    /// <summary>
    /// Computes continuous row-major <c>[0..1]</c> Look-Up visibility weights for every tile in
    /// <paramref name="tileBounds"/> into <paramref name="weightsOut"/> (length at least
    /// <c>tileBounds.Width * tileBounds.Height</c>), enabling smooth blurred fade-to-black rendering.
    /// </summary>
    public void ComputeLookUpVisibilityWeights(
        EntityUid? lowerGridUid,
        ZOpeningCacheComponent? lowerCache,
        ZOpeningCacheComponent? upperCache,
        Vector2 eyeTilePos,
        Box2i tileBounds,
        Span<float> weightsOut,
        out bool hasAnyVisible)
    {
        hasAnyVisible = false;
        var width = tileBounds.Width;
        var height = tileBounds.Height;
        if (width <= 0 || height <= 0 || weightsOut.Length < width * height)
            return;

        var deck0VisibleSet = ResolveDeck0VisibleSet(lowerGridUid, lowerCache, eyeTilePos, tileBounds);

        var idx = 0;
        for (var ty = tileBounds.Bottom; ty < tileBounds.Top; ty++)
        {
            for (var tx = tileBounds.Left; tx < tileBounds.Right; tx++)
            {
                var weight = ComputeLookUpTileVisibility(lowerCache, upperCache, eyeTilePos, new Vector2i(tx, ty), deck0VisibleSet);
                weightsOut[idx++] = weight;
                if (weight > 0f)
                    hasAnyVisible = true;
            }
        }
    }

    private IReadOnlySet<Vector2i>? ResolveDeck0VisibleSet(
        EntityUid? lowerGridUid,
        ZOpeningCacheComponent? lowerCache,
        Vector2 eyeTilePos,
        Box2i tileBounds)
    {
        if (lowerGridUid is not { Valid: true } lGrid || lowerCache == null)
            return null;

        var eyeTile = new Vector2i((int) MathF.Floor(eyeTilePos.X), (int) MathF.Floor(eyeTilePos.Y));
        var maxDx = Math.Max(Math.Abs(eyeTile.X - tileBounds.Left), Math.Abs(tileBounds.Right - 1 - eyeTile.X));
        var maxDy = Math.Max(Math.Abs(eyeTile.Y - tileBounds.Bottom), Math.Abs(tileBounds.Top - 1 - eyeTile.Y));
        var radius = Math.Max(maxDx, maxDy) + 1;
        if (radius > MaxShadowcastRadius)
            return null;

        var nearEdgeMask = ComputeNearEdgeMask(eyeTilePos.X, eyeTilePos.Y, eyeTile);
        return GetVisibleTileSet(lGrid, lowerCache, eyeTile, nearEdgeMask, radius, tileBounds);
    }

    /// <summary>
    /// Convenience world-space check for click/interaction gating during Look-Up: returns true iff
    /// <paramref name="targetWorldPos"/> on Deck <c>+1</c> is visible to a normal viewer at
    /// <paramref name="eyeWorldPos"/> on Deck <c>0</c>.
    /// </summary>
    public bool IsWorldPosVisibleLookingUp(
        MapId lowerMapId,
        MapId upperMapId,
        Vector2 eyeWorldPos,
        Vector2 targetWorldPos)
    {
        MapGridComponent? lowerGrid = null;
        ZOpeningCacheComponent? lowerCache = null;
        if (_map.TryFindGridAt(lowerMapId, eyeWorldPos, out var lowerGridUid, out lowerGrid) && lowerGrid.TileSize > 0f)
            lowerCache = _openingCache.EnsureCache(lowerGridUid, lowerGrid);

        EntityUid upperGridUid = EntityUid.Invalid;
        MapGridComponent? upperGrid = null;
        ZOpeningCacheComponent? upperCache = null;
        if (lowerGridUid.IsValid() &&
            _zLevels.TryGetDeckGridOffset(lowerGridUid, +1, out var sibUpperUid) &&
            _gridQuery.TryComp(sibUpperUid, out upperGrid) &&
            upperGrid.TileSize > 0f)
        {
            upperGridUid = sibUpperUid;
            upperCache = _openingCache.EnsureCache(upperGridUid, upperGrid);
        }
        else if (_map.TryFindGridAt(upperMapId, targetWorldPos, out var foundUpperUid, out upperGrid) && upperGrid.TileSize > 0f)
        {
            upperGridUid = foundUpperUid;
            upperCache = _openingCache.EnsureCache(upperGridUid, upperGrid);
        }
        else if (_map.TryFindGridAt(upperMapId, eyeWorldPos, out var fallbackUpperUid, out var fallbackUpperGrid) &&
                 fallbackUpperGrid.TileSize > 0f)
        {
            upperGridUid = fallbackUpperUid;
            upperGrid = fallbackUpperGrid;
            upperCache = _openingCache.EnsureCache(upperGridUid, upperGrid);
        }

        if (!lowerGridUid.IsValid() &&
            upperGridUid.IsValid() &&
            _zLevels.TryGetDeckGridOffset(upperGridUid, -1, out var sibLowerUid) &&
            _gridQuery.TryComp(sibLowerUid, out lowerGrid) &&
            lowerGrid.TileSize > 0f)
        {
            lowerGridUid = sibLowerUid;
            lowerCache = _openingCache.EnsureCache(lowerGridUid, lowerGrid);
        }

        // Reference frame: prefer upperGrid (or lowerGrid if upper is empty space)
        var refGridUid = upperGrid != null ? upperGridUid : lowerGridUid;
        var refGrid = upperGrid ?? lowerGrid;
        if (!refGridUid.IsValid() || refGrid == null || refGrid.TileSize <= 0f)
            return true;

        var invMatrix = _transform.GetInvWorldMatrix(refGridUid);
        var tileSize = refGrid.TileSize;
        var eyeLocal = Vector2.Transform(eyeWorldPos, invMatrix) / tileSize;
        var targetLocal = Vector2.Transform(targetWorldPos, invMatrix) / tileSize;
        var targetTile = new Vector2i((int) MathF.Floor(targetLocal.X), (int) MathF.Floor(targetLocal.Y));

        // If lower and upper grids are NOT aligned siblings/co-located, don't mix their local coordinates on lowerCache
        var alignedLowerCache = lowerCache != null &&
                                (lowerGridUid == refGridUid ||
                                 (upperGrid != null &&
                                  ((_zLevels.TryGetDeckGridOffset(lowerGridUid, +1, out var checkUpper) && checkUpper == upperGridUid) ||
                                   (MathF.Abs(lowerGrid!.TileSize - refGrid.TileSize) < 1e-4f &&
                                    Vector2.DistanceSquared(_transform.GetWorldPosition(lowerGridUid), _transform.GetWorldPosition(refGridUid)) < 1e-3f &&
                                    MathF.Abs((float) Angle.ShortestDistance(_transform.GetWorldRotation(lowerGridUid), _transform.GetWorldRotation(refGridUid))) < 1e-3f))))
            ? lowerCache
            : null;

        return IsLookUpTileVisible(alignedLowerCache, upperCache, eyeLocal, targetTile);
    }
}
