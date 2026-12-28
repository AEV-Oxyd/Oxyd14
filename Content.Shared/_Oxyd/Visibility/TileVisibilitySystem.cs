using System.Numerics;
using Content.Shared._Oxyd.ZLevels.Components;
using Content.Shared._Oxyd.ZLevels.Systems;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;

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
    [Dependency] private ZOpeningCacheSystem _openingCache = default!;

    // 2. EntityQuery dependencies
    [Dependency] private EntityQuery<MapGridComponent> _gridQuery = default!;

    // 4. Constant values
    public const int MaxShadowcastRadius = 36;
    private const int ScratchGridSide = (MaxShadowcastRadius + 1) * 2 + 1;
    private const float EdgePeekMargin = 0.28f;

    /// <summary>
    /// Normalized 3D Look-Up geometry constants (deck height = 1.0 tile):
    /// eye sits at Z = 0.40 on Deck 0, ceiling slab occupies Z in [0.95, 1.05],
    /// and upper-deck features (mobs, furniture, floor rims) are sampled at Z = 1.40.
    /// Produces crossing fractions t_bot = 0.55 and t_top = 0.65 along the 3D ray so:
    /// - standing close to an overhang edge blocks tiles behind the lip (fully blacked out);
    /// - stepping back to a more obtuse view angle progressively reveals deeper upper-deck tiles;
    /// - ceiling slab thickness prevents impossible grazing rays through distant 1-tile pinholes.
    /// </summary>
    public const float LookUpEyeHeightZ = 0.40f;
    public const float LookUpCeilingSlabBottomZ = 0.95f;
    public const float LookUpCeilingSlabTopZ = 1.05f;
    public const float LookUpTargetHeightZ = 1.40f;
    public const float LookUpCeilingCrossMinT = (LookUpCeilingSlabBottomZ - LookUpEyeHeightZ) / (LookUpTargetHeightZ - LookUpEyeHeightZ);
    public const float LookUpCeilingCrossMaxT = (LookUpCeilingSlabTopZ - LookUpEyeHeightZ) / (LookUpTargetHeightZ - LookUpEyeHeightZ);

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
    /// Evaluates whether tile <paramref name="targetTile"/> on Deck <c>+1</c> is physically visible to a normal
    /// player looking up from continuous tile-space position <paramref name="eyeTilePos"/> on Deck <c>0</c>.
    /// Takes into account:
    /// <list type="bullet">
    ///   <item>Deck <c>0</c> 2D walls/occluders (<paramref name="lowerCache"/>).</item>
    ///   <item>Deck <c>+1</c> roof/floor blockage vs open/transparent tiles (<paramref name="upperCache"/>).</item>
    ///   <item>3D view-angle geometry: looking straight up under a solid roof blocks it, nearby open tiles remain visible,
    ///         standing close to an overhang blocks upper-deck tiles behind the lip, and stepping back to a more obtuse
    ///         viewing angle reveals deeper tiles on Deck <c>+1</c>.</item>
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

        // Case 1: Target tile on Deck +1 is itself an open/transparent ceiling tile (OpenSpace, FloorGlass, Lattice,
        // StairwellOpen, or exterior space). Reachable iff Deck 0 2D LOS reaches it.
        var targetIsOpen = upperCache == null || ZOpeningCacheSystem.IsTileOpenDownward(upperCache, targetTile);
        if (targetIsOpen)
        {
            if (deck0VisibleSet != null)
                return deck0VisibleSet.Contains(targetTile);

            return HasLineOfSightTileCoords(lowerCache, eyeTilePos, targetCenter, ignoreStartTile: true, ignoreEndTile: false);
        }

        // Case 2: Target tile on Deck +1 has a solid floor/roof.
        // Trace the 3D ray from (eyeTilePos, LookUpEyeHeightZ) to (targetCenter, LookUpTargetHeightZ).
        // The ray must pass cleanly through open ceiling tiles across the ceiling slab [LookUpCeilingSlabBottomZ..TopZ],
        // stay unoccluded on Deck 0 up to the ceiling crossing, and stay unoccluded on Deck +1 after emerging.
        var rayVec = targetCenter - eyeTilePos;
        if (rayVec.LengthSquared() < 1e-6f)
            return false; // Directly overhead solid roof -> blocked!

        var ceilBottomPos = eyeTilePos + rayVec * LookUpCeilingCrossMinT;
        var ceilTopPos = eyeTilePos + rayVec * LookUpCeilingCrossMaxT;

        var ceilBottomTile = new Vector2i((int) MathF.Floor(ceilBottomPos.X), (int) MathF.Floor(ceilBottomPos.Y));
        var ceilTopTile = new Vector2i((int) MathF.Floor(ceilTopPos.X), (int) MathF.Floor(ceilTopPos.Y));

        // Both ceiling-slab entry and exit must be open on Deck +1 (solid roof or overhang blocks the view angle!)
        if (!ZOpeningCacheSystem.IsTileOpenDownward(upperCache!, ceilBottomTile))
            return false;

        if (ceilTopTile != ceilBottomTile && !ZOpeningCacheSystem.IsTileOpenDownward(upperCache!, ceilTopTile))
            return false;

        // Deck 0 LOS check: player's view to the ceiling opening must not be blocked by Deck 0 walls
        if (lowerCache != null)
        {
            if (deck0VisibleSet != null && !deck0VisibleSet.Contains(ceilBottomTile))
                return false;

            if (!HasLineOfSightTileCoords(lowerCache, eyeTilePos, ceilBottomPos, ignoreStartTile: true, ignoreEndTile: false))
                return false;
        }

        // Deck +1 LOS check: after emerging above the ceiling opening, Deck +1 walls block anything behind them
        // (ignoreEndTile: true so the front face of a Deck +1 wall itself is still visible!)
        if (!HasLineOfSightTileCoords(upperCache, ceilTopPos, targetCenter, ignoreStartTile: true, ignoreEndTile: true))
            return false;

        return true;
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

        IReadOnlySet<Vector2i>? deck0VisibleSet = null;
        if (lowerGridUid is { Valid: true } lGrid && lowerCache != null)
        {
            var eyeTile = new Vector2i((int) MathF.Floor(eyeTilePos.X), (int) MathF.Floor(eyeTilePos.Y));
            var maxDx = Math.Max(Math.Abs(eyeTile.X - tileBounds.Left), Math.Abs(tileBounds.Right - 1 - eyeTile.X));
            var maxDy = Math.Max(Math.Abs(eyeTile.Y - tileBounds.Bottom), Math.Abs(tileBounds.Top - 1 - eyeTile.Y));
            var radius = Math.Max(maxDx, maxDy) + 1;
            if (radius <= MaxShadowcastRadius)
            {
                var nearEdgeMask = ComputeNearEdgeMask(eyeTilePos.X, eyeTilePos.Y, eyeTile);
                deck0VisibleSet = GetVisibleTileSet(lGrid, lowerCache, eyeTile, nearEdgeMask, radius, tileBounds);
            }
        }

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

        MapGridComponent? upperGrid = null;
        ZOpeningCacheComponent? upperCache = null;
        if (_map.TryFindGridAt(upperMapId, targetWorldPos, out var upperGridUid, out upperGrid) && upperGrid.TileSize > 0f)
            upperCache = _openingCache.EnsureCache(upperGridUid, upperGrid);
        else if (lowerGridUid.IsValid() &&
                 _gridQuery.TryComp(lowerGridUid, out _) &&
                 _map.TryFindGridAt(upperMapId, eyeWorldPos, out var fallbackUpperUid, out var fallbackUpperGrid) &&
                 fallbackUpperGrid.TileSize > 0f)
        {
            upperGridUid = fallbackUpperUid;
            upperGrid = fallbackUpperGrid;
            upperCache = _openingCache.EnsureCache(upperGridUid, upperGrid);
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

        // If lower and upper grids are NOT aligned siblings, don't mix their local coordinates on lowerCache
        var alignedLowerCache = lowerCache != null && lowerGridUid == refGridUid
            ? lowerCache
            : (lowerCache != null && upperGrid != null &&
               Vector2.DistanceSquared(_transform.GetWorldPosition(lowerGridUid), _transform.GetWorldPosition(upperGridUid)) < 1e-3f &&
               MathF.Abs((float) (_transform.GetWorldRotation(lowerGridUid) - _transform.GetWorldRotation(upperGridUid))) < 1e-3f
                ? lowerCache
                : null);

        return IsLookUpTileVisible(alignedLowerCache, upperCache, eyeLocal, targetTile);
    }
}
