using System.Numerics;
using System.Runtime.InteropServices;
using Content.Shared._Oxyd.ZLevels.Components;
using Content.Shared._Oxyd.ZLevels.Systems;
using Content.Shared.Light.Components;
using Content.Shared.Light.EntitySystems;
using Content.Shared.Maps;
using Robust.Client.Graphics;
using Robust.Shared.Enums;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Map.Enumerators;
using Robust.Shared.Physics;

namespace Content.Client.Light;

public sealed partial class RoofOverlay : Overlay
{
    private readonly IEntityManager _entManager;
    [Dependency] private IOverlayManager _overlay = default!;

    private readonly EntityLookupSystem _lookup;
    private readonly SharedMapSystem _mapSystem;
    private readonly SharedRoofSystem _roof = default!;
    private readonly SharedTransformSystem _xformSystem;
    private readonly ZOpeningCacheSystem _openingCache;
    private readonly TurfSystem _turf;

    private const int MaxVerticalRoofScanDecks = 32;

    private List<Entity<MapGridComponent>> _grids = new();
    private readonly List<ZOpeningCacheComponent> _upperDeckCaches = new(8);
    private readonly List<WorldRect> _roofRects = new(256);

    public override OverlaySpace Space => OverlaySpace.BeforeLighting;

    public const int ContentZIndex = BeforeLightTargetOverlay.ContentZIndex + 1;

    public RoofOverlay(IEntityManager entManager)
    {
        _entManager = entManager;
        IoCManager.InjectDependencies(this);

        _lookup = _entManager.System<EntityLookupSystem>();
        _mapSystem = _entManager.System<SharedMapSystem>();
        _roof = _entManager.System<SharedRoofSystem>();
        _xformSystem = _entManager.System<SharedTransformSystem>();
        _openingCache = _entManager.System<ZOpeningCacheSystem>();
        _turf = _entManager.System<TurfSystem>();

        ZIndex = ContentZIndex;
    }

    protected override void Draw(in OverlayDrawArgs args)
    {
        if (args.Viewport.Eye == null || !_entManager.HasComponent<MapLightComponent>(args.MapUid))
            return;

        var viewport = args.Viewport;
        var eye = args.Viewport.Eye;

        var worldHandle = args.WorldHandle;
        var lightoverlay = _overlay.GetOverlay<BeforeLightTargetOverlay>();
        if (!lightoverlay.IsActiveForCurrentPass)
            return;

        var lightRes = lightoverlay.GetCachedForViewport(args.Viewport);
        var bounds = lightoverlay.EnlargedBounds;
        var target = lightRes.EnlargedLightTarget;

        _grids.Clear();
        _mapSystem.FindGridsIntersecting(args.MapId, bounds, ref _grids, approx: true, includeMap: true);
        var isSpaceLightMap = _entManager.HasComponent<SpaceLightComponent>(args.MapUid);
        var lightScale = viewport.LightRenderTarget.Size / (Vector2) viewport.Size;
        var scale = viewport.RenderScale / (Vector2.One / lightScale);

        worldHandle.RenderInRenderTarget(target,
            () =>
            {
                var invMatrix = target.GetWorldToLocalMatrix(eye, scale);

                for (var i = 0; i < _grids.Count; i++)
                {
                    var grid = _grids[i];

                    if (_entManager.TryGetComponent<MultiZGridDeckComponent>(grid.Owner, out var deck))
                    {
                        _grids.RemoveAt(i);
                        i--;

                        // Space maps use MapLightComponent only for outer-space starlight (never overhead sunlight),
                        // so every non-space deck tile is shaded black just like single-Z ImplicitRoofComponent —
                        // even on top decks or enclosed rooms exposed to space from above.
                        // Planetary/custom sunlit maps derive roofs physically from opaque floors on decks above.
                        if (isSpaceLightMap || deck.GridAbove != null)
                            DrawMultiZDeckRoof(worldHandle, grid, deck, bounds, invMatrix, isSpaceLightMap);

                        continue;
                    }

                    if (!_entManager.TryGetComponent(grid.Owner, out ImplicitRoofComponent? roof))
                        continue;

                    var gridMatrix = _xformSystem.GetWorldMatrix(grid.Owner);
                    var matty = Matrix3x2.Multiply(gridMatrix, invMatrix);

                    worldHandle.SetTransform(matty);

                    var tileEnumerator = _mapSystem.GetTilesIntersecting(grid.Owner, grid, bounds);
                    var color = roof.Color;

                    while (tileEnumerator.MoveNext(out var tileRef))
                    {
                        if (_turf.IsSpace(tileRef))
                            continue;

                        var local = _lookup.GetLocalBounds(tileRef, grid.Comp.TileSize);
                        worldHandle.DrawRect(local, color);
                    }

                    // Don't need it for the next stage.
                    _grids.RemoveAt(i);
                    i--;
                }
            }, null);

        if (_grids.Count == 0)
            return;

        worldHandle.RenderInRenderTarget(target,
            () =>
            {
                var invMatrix = target.GetWorldToLocalMatrix(eye, scale);

                foreach (var grid in _grids)
                {
                    if (!_entManager.TryGetComponent(grid.Owner, out RoofComponent? roof))
                        continue;

                    var gridMatrix = _xformSystem.GetWorldMatrix(grid.Owner);
                    var matty = Matrix3x2.Multiply(gridMatrix, invMatrix);

                    worldHandle.SetTransform(matty);

                    var tileEnumerator = _mapSystem.GetTilesIntersecting(grid.Owner, grid, bounds);
                    var roofEnt = (grid.Owner, grid.Comp, roof);

                    // Due to stencilling we essentially draw on unrooved tiles
                    while (tileEnumerator.MoveNext(out var tileRef))
                    {
                        if (_turf.IsSpace(tileRef))
                            continue;

                        var color = _roof.GetColor(roofEnt, tileRef.GridIndices);

                        if (color == null)
                        {
                            continue;
                        }

                        var local = _lookup.GetLocalBounds(tileRef, grid.Comp.TileSize);
                        worldHandle.DrawRect(local, color.Value);
                    }
                }
            }, null);
    }

    private void DrawMultiZDeckRoof(
        DrawingHandleWorld worldHandle,
        Entity<MapGridComponent> grid,
        MultiZGridDeckComponent deck,
        Box2Rotated bounds,
        Matrix3x2 invMatrix,
        bool isSpaceLightMap)
    {
        var tileSize = grid.Comp.TileSize;
        if (tileSize <= 0f)
            return;

        _upperDeckCaches.Clear();
        if (!isSpaceLightMap)
        {
            // Collect all aligned upper deck caches once per grid instead of walking components per tile
            var curDeck = deck;
            var steps = 0;
            while (steps++ < MaxVerticalRoofScanDecks &&
                   curDeck.GridAbove is { } aboveUid &&
                   _entManager.TryGetComponent<MapGridComponent>(aboveUid, out var aboveGrid))
            {
                var aboveCache = _openingCache.EnsureCache(aboveUid, aboveGrid);
                if (aboveCache.Chunks.Count > 0)
                    _upperDeckCaches.Add(aboveCache);

                if (!_entManager.TryGetComponent<MultiZGridDeckComponent>(aboveUid, out curDeck))
                    break;
            }

            if (_upperDeckCaches.Count == 0)
                return;
        }

        var currentCache = _openingCache.EnsureCache(grid.Owner, grid.Comp);
        if (currentCache.Chunks.Count == 0)
            return;

        var (_, _, deckMatrix, deckInvMatrix) = _xformSystem.GetWorldPositionRotationMatrixWithInv(grid.Owner);
        var localBounds = deckInvMatrix.TransformBox(bounds);

        var minTileX = (int) MathF.Floor(localBounds.Left / tileSize);
        var minTileY = (int) MathF.Floor(localBounds.Bottom / tileSize);
        var maxTileX = (int) MathF.Floor(localBounds.Right / tileSize);
        var maxTileY = (int) MathF.Floor(localBounds.Top / tileSize);

        if (currentCache.HasAnyTiles)
        {
            var gBounds = currentCache.GridTileBounds;
            minTileX = Math.Max(minTileX, gBounds.Left);
            minTileY = Math.Max(minTileY, gBounds.Bottom);
            maxTileX = Math.Min(maxTileX, gBounds.Right - 1);
            maxTileY = Math.Min(maxTileY, gBounds.Top - 1);
            if (minTileX > maxTileX || minTileY > maxTileY)
                return;
        }

        var minChunkX = ZOpeningCacheComponent.FloorDiv(minTileX, ZOpeningCacheComponent.ChunkSize);
        var minChunkY = ZOpeningCacheComponent.FloorDiv(minTileY, ZOpeningCacheComponent.ChunkSize);
        var maxChunkX = ZOpeningCacheComponent.FloorDiv(maxTileX, ZOpeningCacheComponent.ChunkSize);
        var maxChunkY = ZOpeningCacheComponent.FloorDiv(maxTileY, ZOpeningCacheComponent.ChunkSize);

        _roofRects.Clear();

        for (var cy = minChunkY; cy <= maxChunkY; cy++)
        {
            var chunkBaseY = cy * ZOpeningCacheComponent.ChunkSize;
            var ly0 = Math.Max(0, minTileY - chunkBaseY);
            var ly1 = Math.Min(ZOpeningCacheComponent.ChunkSize - 1, maxTileY - chunkBaseY);

            for (var cx = minChunkX; cx <= maxChunkX; cx++)
            {
                var chunkCoords = new Vector2i(cx, cy);
                if (!currentCache.Chunks.TryGetValue(chunkCoords, out var curChunk) || curChunk.NonSpaceMask == 0UL)
                    continue;

                ulong opaqueAboveMask = 0UL;
                if (!isSpaceLightMap)
                {
                    for (var u = 0; u < _upperDeckCaches.Count; u++)
                    {
                        if (_upperDeckCaches[u].Chunks.TryGetValue(chunkCoords, out var upperChunk))
                        {
                            opaqueAboveMask |= ~upperChunk.OpenTileMask;
                            if (opaqueAboveMask == ulong.MaxValue)
                                break;
                        }
                    }
                }

                var shadedMask = ComputeMultiZRoofShadedMask(curChunk.NonSpaceMask, opaqueAboveMask, isSpaceLightMap);
                if (shadedMask == 0UL)
                    continue;

                var chunkBaseX = cx * ZOpeningCacheComponent.ChunkSize;
                var lx0 = Math.Max(0, minTileX - chunkBaseX);
                var lx1 = Math.Min(ZOpeningCacheComponent.ChunkSize - 1, maxTileX - chunkBaseX);

                // Entire 8x8 chunk is solid non-space and shaded by opaque floor above -> emit 1 rect instead of 64
                if (shadedMask == ulong.MaxValue && lx0 == 0 && ly0 == 0 && lx1 == 7 && ly1 == 7)
                {
                    var rect = new Box2(
                        chunkBaseX * tileSize,
                        chunkBaseY * tileSize,
                        (chunkBaseX + ZOpeningCacheComponent.ChunkSize) * tileSize,
                        (chunkBaseY + ZOpeningCacheComponent.ChunkSize) * tileSize);
                    _roofRects.Add(new WorldRect(rect, Color.Black));
                    continue;
                }

                // Horizontal run-length batching per row
                var rowClampMask = ((1u << (lx1 - lx0 + 1)) - 1u) << lx0;
                for (var ly = ly0; ly <= ly1; ly++)
                {
                    var rowBits = (uint) ((shadedMask >> (ly << 3)) & 0xFFUL) & rowClampMask;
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
                        _roofRects.Add(new WorldRect(rect, Color.Black));
                    }
                }
            }
        }

        if (_roofRects.Count == 0)
            return;

        var deckMatty = Matrix3x2.Multiply(deckMatrix, invMatrix);
        worldHandle.SetTransform(deckMatty);
        worldHandle.DrawRectsUnmodulated(CollectionsMarshal.AsSpan(_roofRects));
    }

    internal static ulong ComputeMultiZRoofShadedMask(ulong nonSpaceMask, ulong opaqueAboveMask, bool isSpaceLightMap)
    {
        return isSpaceLightMap ? nonSpaceMask : nonSpaceMask & opaqueAboveMask;
    }
}
