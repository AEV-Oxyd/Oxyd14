using System.Numerics;
using System.Runtime.InteropServices;
using Content.Client.Graphics;
using Content.Shared._Oxyd.ZLevels.Components;
using Content.Shared._Oxyd.ZLevels.Systems;
using Content.Shared.Maps;
using Robust.Client.Graphics;
using Robust.Shared.Enums;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Timing;

namespace Content.Client.Light.EntitySystems;

/// <summary>
/// Builds viewport-sized masks for grid contents that need to be reused by world overlays.
/// </summary>
public sealed partial class GridStencilSystem : EntitySystem
{
    public delegate bool TileStencilPredicate(Entity<MapGridComponent> grid, TileRef tile);

    [Dependency] private IClyde _clyde = default!;
    [Dependency] private IGameTiming _timing = default!;
    [Dependency] private EntityLookupSystem _lookup = default!;
    [Dependency] private SharedMapSystem _map = default!;
    [Dependency] private SharedTransformSystem _xform = default!;
    [Dependency] private TurfSystem _turf = default!;
    [Dependency] private ZOpeningCacheSystem _openingCache = default!;

    private readonly OverlayResourceCache<CachedResources> _resources = new();
    private List<Entity<MapGridComponent>> _grids = new();
    private readonly List<WorldRect> _rects = new();

    /// <summary>
    /// Returns a viewport-sized texture where non-space grid tiles are white and everything else is transparent.
    /// The texture is rebuilt at most once per viewport per frame.
    /// </summary>
    public IRenderTexture GetNonSpaceStencil(in OverlayDrawArgs args)
    {
        var viewport = args.Viewport;
        var target = viewport.RenderTarget;
        var res = _resources.GetForViewport(viewport, static _ => new CachedResources());
        var targetRes = res.GetOrCreate("non-space");

        if (targetRes.Target?.Texture.Size != target.Size)
        {
            targetRes.Target?.Dispose();
            targetRes.Target = _clyde.CreateRenderTarget(target.Size,
                new RenderTargetFormatParameters(RenderTargetColorFormat.Rgba8Srgb),
                name: "non-space-grid-stencil");
            targetRes.LastFrame = 0;
        }

        var worldHandle = args.WorldHandle;
        var invMatrix = viewport.GetWorldToLocalMatrix();
        var mapId = args.MapId;
        var worldBounds = args.WorldBounds;

        if (targetRes.LastFrame == _timing.CurFrame &&
            targetRes.LastMapId == mapId &&
            targetRes.LastWorldBounds.Equals(worldBounds))
        {
            return targetRes.Target!;
        }

        targetRes.LastFrame = _timing.CurFrame;
        targetRes.LastMapId = mapId;
        targetRes.LastWorldBounds = worldBounds;

        worldHandle.RenderInRenderTarget(targetRes.Target,
            () =>
            {
                _grids.Clear();
                _map.FindGridsIntersecting(mapId, worldBounds, ref _grids);

                foreach (var grid in _grids)
                {
                    var tileSize = grid.Comp.TileSize;
                    if (tileSize <= 0f)
                        continue;

                    var (_, _, gridMatrix, gridInvMatrix) = _xform.GetWorldPositionRotationMatrixWithInv(grid.Owner);
                    var worldToTextureMatrix = Matrix3x2.Multiply(gridMatrix, invMatrix);
                    worldHandle.SetTransform(worldToTextureMatrix);
                    _rects.Clear();

                    var cache = _openingCache.EnsureCache(grid.Owner, grid.Comp);
                    if (!cache.HasAnyTiles || cache.Chunks.Count == 0)
                        continue;

                    var localBounds = gridInvMatrix.TransformBox(worldBounds);
                    var minTileX = Math.Max((int) MathF.Floor(localBounds.Left / tileSize), cache.GridTileBounds.Left);
                    var minTileY = Math.Max((int) MathF.Floor(localBounds.Bottom / tileSize), cache.GridTileBounds.Bottom);
                    var maxTileX = Math.Min((int) MathF.Floor(localBounds.Right / tileSize), cache.GridTileBounds.Right - 1);
                    var maxTileY = Math.Min((int) MathF.Floor(localBounds.Top / tileSize), cache.GridTileBounds.Top - 1);
                    if (minTileX > maxTileX || minTileY > maxTileY)
                        continue;

                    var minChunkX = ZOpeningCacheComponent.FloorDiv(minTileX, ZOpeningCacheComponent.ChunkSize);
                    var minChunkY = ZOpeningCacheComponent.FloorDiv(minTileY, ZOpeningCacheComponent.ChunkSize);
                    var maxChunkX = ZOpeningCacheComponent.FloorDiv(maxTileX, ZOpeningCacheComponent.ChunkSize);
                    var maxChunkY = ZOpeningCacheComponent.FloorDiv(maxTileY, ZOpeningCacheComponent.ChunkSize);

                    for (var cy = minChunkY; cy <= maxChunkY; cy++)
                    {
                        var chunkBaseY = cy * ZOpeningCacheComponent.ChunkSize;
                        var ly0 = Math.Max(0, minTileY - chunkBaseY);
                        var ly1 = Math.Min(ZOpeningCacheComponent.ChunkSize - 1, maxTileY - chunkBaseY);

                        for (var cx = minChunkX; cx <= maxChunkX; cx++)
                        {
                            if (!cache.Chunks.TryGetValue(new Vector2i(cx, cy), out var chunk))
                                continue;

                            // Fast path: chunk has no transparent-Z tiles inside NonSpaceMask -> NonSpaceMask is exact.
                            // Only for chunks with FloorGlass / Lattice / StairwellOpen / OpenSpace bits, test those bits via IsTileOpenFloorZ.
                            var solidMask = chunk.NonSpaceMask;
                            var ambiguousMask = chunk.NonSpaceMask & chunk.OpenTileMask;
                            if (ambiguousMask != 0UL)
                            {
                                var baseX = cx * ZOpeningCacheComponent.ChunkSize;
                                var baseY = cy * ZOpeningCacheComponent.ChunkSize;
                                var probe = ambiguousMask;
                                while (probe != 0UL)
                                {
                                    var bitIdx = System.Numerics.BitOperations.TrailingZeroCount(probe);
                                    probe &= probe - 1UL;
                                    var tx = baseX + (bitIdx & 7);
                                    var ty = baseY + (bitIdx >> 3);
                                    if (_map.TryGetTile(grid.Comp, new Vector2i(tx, ty), out var tile) &&
                                        _turf.IsTileOpenFloorZ(tile))
                                    {
                                        solidMask &= ~(1UL << bitIdx);
                                    }
                                }
                            }
                            if (solidMask == 0UL)
                                continue;

                            var chunkBaseX = cx * ZOpeningCacheComponent.ChunkSize;
                            var lx0 = Math.Max(0, minTileX - chunkBaseX);
                            var lx1 = Math.Min(ZOpeningCacheComponent.ChunkSize - 1, maxTileX - chunkBaseX);

                            if (solidMask == ulong.MaxValue && lx0 == 0 && ly0 == 0 && lx1 == 7 && ly1 == 7)
                            {
                                var rect = new Box2(
                                    chunkBaseX * tileSize,
                                    chunkBaseY * tileSize,
                                    (chunkBaseX + ZOpeningCacheComponent.ChunkSize) * tileSize,
                                    (chunkBaseY + ZOpeningCacheComponent.ChunkSize) * tileSize);
                                _rects.Add(new WorldRect(rect, Color.White));
                                continue;
                            }

                            var rowClampMask = ((1u << (lx1 - lx0 + 1)) - 1u) << lx0;
                            for (var ly = ly0; ly <= ly1; ly++)
                            {
                                var rowBits = (uint) ((solidMask >> (ly << 3)) & 0xFFUL) & rowClampMask;
                                if (rowBits == 0u)
                                    continue;

                                var tileY0 = (chunkBaseY + ly) * tileSize;
                                var tileY1 = tileY0 + tileSize;
                                var x = lx0;
                                while (x <= lx1)
                                {
                                    if ((rowBits & (1u << x)) == 0u)
                                    {
                                        x++;
                                        continue;
                                    }

                                    var runStart = x;
                                    while (x <= lx1 && (rowBits & (1u << x)) != 0u)
                                        x++;

                                    var rect = new Box2(
                                        (chunkBaseX + runStart) * tileSize,
                                        tileY0,
                                        (chunkBaseX + x) * tileSize,
                                        tileY1);
                                    _rects.Add(new WorldRect(rect, Color.White));
                                }
                            }
                        }
                    }

                    if (_rects.Count > 0)
                        worldHandle.DrawRectsUnmodulated(CollectionsMarshal.AsSpan(_rects));
                }
            },
            Color.Transparent);

        return targetRes.Target!;
    }

    private IRenderTexture GetTileBoundsStencil(
        in OverlayDrawArgs args,
        string key,
        string name,
        Predicate<Tile> predicate)
    {
        var viewport = args.Viewport;
        var target = viewport.RenderTarget;
        var res = _resources.GetForViewport(viewport, static _ => new CachedResources());
        var targetRes = res.GetOrCreate(key);

        if (targetRes.Target?.Texture.Size != target.Size)
        {
            targetRes.Target?.Dispose();
            targetRes.Target = _clyde.CreateRenderTarget(target.Size,
                new RenderTargetFormatParameters(RenderTargetColorFormat.Rgba8Srgb),
                name: name);
            targetRes.LastFrame = 0;
        }

        var worldHandle = args.WorldHandle;
        var invMatrix = viewport.GetWorldToLocalMatrix();
        var mapId = args.MapId;
        var worldBounds = args.WorldBounds;

        if (targetRes.LastFrame == _timing.CurFrame &&
            targetRes.LastMapId == mapId &&
            targetRes.LastWorldBounds.Equals(worldBounds))
        {
            return targetRes.Target!;
        }

        targetRes.LastFrame = _timing.CurFrame;
        targetRes.LastMapId = mapId;
        targetRes.LastWorldBounds = worldBounds;

        worldHandle.RenderInRenderTarget(targetRes.Target,
            () =>
            {
                _grids.Clear();
                _map.FindGridsIntersecting(mapId, worldBounds, ref _grids);

                foreach (var grid in _grids)
                {
                    var worldToTextureMatrix = Matrix3x2.Multiply(_xform.GetWorldMatrix(grid.Owner), invMatrix);
                    var tiles = _map.GetTilesIntersecting(grid.Owner, grid, worldBounds);
                    worldHandle.SetTransform(worldToTextureMatrix);
                    _rects.Clear();

                    while (tiles.MoveNext(out var tileRef))
                    {
                        if (!predicate(tileRef.Tile))
                            continue;

                        var bounds = _lookup.GetLocalBounds(tileRef, grid.Comp.TileSize);
                        _rects.Add(new WorldRect(bounds, Color.White));
                    }

                    worldHandle.DrawRectsUnmodulated(CollectionsMarshal.AsSpan(_rects));
                }
            },
            Color.Transparent);

        return targetRes.Target!;
    }

    /// <summary>
    /// Returns a viewport-sized texture where tiles accepted by <paramref name="predicate"/> are white and everything else is transparent.
    /// </summary>
    public IRenderTexture GetTileStencil(
        in OverlayDrawArgs args,
        string key,
        string name,
        TileStencilPredicate predicate)
    {
        var viewport = args.Viewport;
        var target = viewport.RenderTarget;
        var res = _resources.GetForViewport(viewport, static _ => new CachedResources());
        var targetRes = res.GetOrCreate(key);

        if (targetRes.Target?.Texture.Size != target.Size)
        {
            targetRes.Target?.Dispose();
            targetRes.Target = _clyde.CreateRenderTarget(target.Size,
                new RenderTargetFormatParameters(RenderTargetColorFormat.Rgba8Srgb),
                name: name);
            targetRes.LastFrame = 0;
        }

        var worldHandle = args.WorldHandle;
        var invMatrix = viewport.GetWorldToLocalMatrix();
        var mapId = args.MapId;
        var worldBounds = args.WorldBounds;

        if (targetRes.LastFrame == _timing.CurFrame &&
            targetRes.LastMapId == mapId &&
            targetRes.LastWorldBounds.Equals(worldBounds))
        {
            return targetRes.Target!;
        }

        targetRes.LastFrame = _timing.CurFrame;
        targetRes.LastMapId = mapId;
        targetRes.LastWorldBounds = worldBounds;

        worldHandle.RenderInRenderTarget(targetRes.Target,
            () =>
            {
                _grids.Clear();
                _map.FindGridsIntersecting(mapId, worldBounds, ref _grids);

                foreach (var grid in _grids)
                {
                    var transform = _xform.GetWorldMatrix(grid.Owner);
                    var worldToTextureMatrix = Matrix3x2.Multiply(transform, invMatrix);
                    var tiles = _map.GetTilesIntersecting(grid.Owner, grid, worldBounds);
                    worldHandle.SetTransform(worldToTextureMatrix);
                    _rects.Clear();

                    while (tiles.MoveNext(out var tileRef))
                    {
                        if (!predicate(grid, tileRef))
                            continue;

                        var bounds = _lookup.GetLocalBounds(tileRef, grid.Comp.TileSize);
                        _rects.Add(new WorldRect(bounds, Color.White));
                    }

                    worldHandle.DrawRectsUnmodulated(CollectionsMarshal.AsSpan(_rects));
                }
            },
            Color.Transparent);

        return targetRes.Target!;
    }

    public override void Shutdown()
    {
        base.Shutdown();
        _resources.Dispose();
    }

    private sealed class CachedResources : IDisposable
    {
        private readonly Dictionary<string, CachedTarget> _targets = new();

        public CachedTarget GetOrCreate(string key)
        {
            if (_targets.TryGetValue(key, out var target))
                return target;

            target = new CachedTarget();
            _targets.Add(key, target);
            return target;
        }

        public void Dispose()
        {
            foreach (var target in _targets.Values)
            {
                target.Target?.Dispose();
            }

            _targets.Clear();
        }
    }

    private sealed class CachedTarget
    {
        public IRenderTexture? Target;
        public uint LastFrame;
        public MapId LastMapId;
        public Box2Rotated LastWorldBounds;
    }
}
