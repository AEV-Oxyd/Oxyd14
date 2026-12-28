using System.Numerics;
using System.Runtime.InteropServices;
using Content.Client._Oxyd.ZLevels.LookUp;
using Content.Shared._Oxyd.Visibility;
using Content.Shared._Oxyd.ZLevels.Components;
using Content.Shared._Oxyd.ZLevels.Systems;
using Robust.Client.Graphics;
using Robust.Shared.Enums;
using Robust.Shared.Map.Components;

namespace Content.Client._Oxyd.ZLevels.Rendering;

/// <summary>
/// Blacks out roof-blocked, wall-blocked, and view-angle-occluded tiles on Deck <c>+1</c>
/// when a normal player looks up in <c>EyeAbove</c> mode.
/// Mirrors the exact same <see cref="TileVisibilitySystem.ComputeLookUpVisibility"/> 3D ray-plane
/// geometry used by <c>Overlay</c> mode in <c>ScalingViewport</c>.
/// </summary>
public sealed partial class ZLookUpOcclusionOverlay : Overlay
{
    private readonly IEntityManager _entManager;
    private readonly ClientZLookUpSystem _lookUp;
    private readonly SharedMapSystem _map;
    private readonly SharedTransformSystem _transform;
    private readonly SharedZLevelsSystem _zLevels;
    private readonly ZOpeningCacheSystem _openingCache;
    private readonly TileVisibilitySystem _tileVisibility;

    private readonly List<Vector2i> _visibleTilesScratch = new(256);
    private readonly List<Vector2i> _occludedTilesScratch = new(512);
    private readonly List<WorldRect> _blackRectsScratch = new(512);

    // Cached occlusion grid so stationary frames perform zero raycast recomputation
    private EntityUid _cacheLowerGrid;
    private EntityUid _cacheUpperGrid;
    private Vector2i _cacheQuantizedEye;
    private Box2i _cacheTileBounds;
    private int _cacheLowerRev = -1;
    private int _cacheUpperRev = -1;

    public override OverlaySpace Space => OverlaySpace.WorldSpace;

    public ZLookUpOcclusionOverlay(IEntityManager entManager)
    {
        _entManager = entManager;
        _lookUp = _entManager.System<ClientZLookUpSystem>();
        _map = _entManager.System<SharedMapSystem>();
        _transform = _entManager.System<SharedTransformSystem>();
        _zLevels = _entManager.System<SharedZLevelsSystem>();
        _openingCache = _entManager.System<ZOpeningCacheSystem>();
        _tileVisibility = _entManager.System<TileVisibilitySystem>();

        // Render above all world sprites and lighting so occluded Deck +1 tiles are fully blacked out
        ZIndex = int.MaxValue / 4;
    }

    protected override bool BeforeDraw(in OverlayDrawArgs args)
    {
        if (!ZLevelRenderContext.LookUpEyeAboveOccluded)
            return false;

        if (args.Viewport.Eye is OxydZEye { IsPrimary: false })
            return false;

        return true;
    }

    protected override void Draw(in OverlayDrawArgs args)
    {
        if (!_lookUp.TryGetLocalLookUpEyeAbove(out _, out var lowerMapId, out _, out var upperMapId, out var playerWorldPos))
            return;

        if (args.MapId != upperMapId)
            return;

        MapGridComponent? lowerGrid = null;
        ZOpeningCacheComponent? lowerCache = null;
        if (_map.TryFindGridAt(lowerMapId, playerWorldPos, out var lowerGridUid, out lowerGrid) && lowerGrid.TileSize > 0f)
            lowerCache = _openingCache.EnsureCache(lowerGridUid, lowerGrid);

        EntityUid upperGridUid = EntityUid.Invalid;
        MapGridComponent? upperGrid = null;
        ZOpeningCacheComponent? upperCache = null;

        if (lowerGridUid.IsValid() &&
            _zLevels.TryGetDeckGridOffset(lowerGridUid, +1, out var sibUpperUid) &&
            _entManager.TryGetComponent(sibUpperUid, out upperGrid) &&
            upperGrid.TileSize > 0f)
        {
            upperGridUid = sibUpperUid;
            upperCache = _openingCache.EnsureCache(upperGridUid, upperGrid);
        }
        else if (_map.TryFindGridAt(upperMapId, playerWorldPos, out var foundUpperUid, out upperGrid) && upperGrid.TileSize > 0f)
        {
            upperGridUid = foundUpperUid;
            upperCache = _openingCache.EnsureCache(upperGridUid, upperGrid);
        }

        var refGridUid = upperGrid != null ? upperGridUid : lowerGridUid;
        var refGrid = upperGrid ?? lowerGrid;
        if (!refGridUid.IsValid() || refGrid == null || refGrid.TileSize <= 0f)
            return;

        var tileSize = refGrid.TileSize;
        var (_, _, refMatrix, refInvMatrix) = _transform.GetWorldPositionRotationMatrixWithInv(refGridUid);
        var localBounds = refInvMatrix.TransformBox(args.WorldBounds);

        var minTileX = (int) MathF.Floor(localBounds.Left / tileSize) - 1;
        var minTileY = (int) MathF.Floor(localBounds.Bottom / tileSize) - 1;
        var maxTileX = (int) MathF.Floor(localBounds.Right / tileSize) + 1;
        var maxTileY = (int) MathF.Floor(localBounds.Top / tileSize) + 1;
        var tileBounds = new Box2i(minTileX, minTileY, maxTileX + 1, maxTileY + 1);

        var eyeLocalTilePos = Vector2.Transform(playerWorldPos, refInvMatrix) / tileSize;
        var quantizedEye = new Vector2i((int) MathF.Round(eyeLocalTilePos.X * 16f), (int) MathF.Round(eyeLocalTilePos.Y * 16f));

        // Only align lowerCache when it shares the same local coordinate frame as refGrid
        var alignedLowerGrid = lowerGridUid == refGridUid ||
                               (lowerGridUid.IsValid() &&
                                upperGridUid.IsValid() &&
                                _zLevels.TryGetDeckGridOffset(lowerGridUid, +1, out var checkUpper) &&
                                checkUpper == upperGridUid)
            ? (EntityUid?) lowerGridUid
            : null;
        var alignedLowerCache = alignedLowerGrid != null ? lowerCache : null;

        var lowerRev = alignedLowerCache?.Revision ?? 0;
        var upperRev = upperCache?.Revision ?? 0;

        if (_cacheLowerGrid != (alignedLowerGrid ?? EntityUid.Invalid) ||
            _cacheUpperGrid != upperGridUid ||
            _cacheQuantizedEye != quantizedEye ||
            _cacheTileBounds != tileBounds ||
            _cacheLowerRev != lowerRev ||
            _cacheUpperRev != upperRev)
        {
            _tileVisibility.ComputeLookUpVisibility(
                alignedLowerGrid,
                alignedLowerCache,
                upperCache,
                eyeLocalTilePos,
                tileBounds,
                _visibleTilesScratch,
                _occludedTilesScratch);

            _blackRectsScratch.Clear();
            BuildMergedTileRects(_occludedTilesScratch, tileSize, _blackRectsScratch);

            _cacheLowerGrid = alignedLowerGrid ?? EntityUid.Invalid;
            _cacheUpperGrid = upperGridUid;
            _cacheQuantizedEye = quantizedEye;
            _cacheTileBounds = tileBounds;
            _cacheLowerRev = lowerRev;
            _cacheUpperRev = upperRev;
        }

        if (_blackRectsScratch.Count == 0)
            return;

        var worldHandle = args.WorldHandle;
        worldHandle.SetTransform(refMatrix);
        worldHandle.DrawRectsUnmodulated(CollectionsMarshal.AsSpan(_blackRectsScratch));
        worldHandle.SetTransform(Matrix3x2.Identity);
    }

    private static void BuildMergedTileRects(List<Vector2i> sortedTiles, float tileSize, List<WorldRect> output)
    {
        // ComputeLookUpVisibility emits tiles in row-major order (ty ascending, tx ascending),
        // so horizontal run-length merging collapses contiguous occluded rows into single quads.
        var count = sortedTiles.Count;
        var i = 0;
        while (i < count)
        {
            var start = sortedTiles[i];
            var runEndX = start.X;
            i++;
            while (i < count && sortedTiles[i].Y == start.Y && sortedTiles[i].X == runEndX + 1)
            {
                runEndX = sortedTiles[i].X;
                i++;
            }

            var box = new Box2(
                start.X * tileSize,
                start.Y * tileSize,
                (runEndX + 1) * tileSize,
                (start.Y + 1) * tileSize);
            output.Add(new WorldRect(box, Color.Black));
        }
    }
}
