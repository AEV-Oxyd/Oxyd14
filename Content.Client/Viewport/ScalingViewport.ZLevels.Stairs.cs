using System;
using System.Collections.Generic;
using System.Numerics;
using Content.Shared._Oxyd.ZLevels.Stairs;
using Content.Shared._Oxyd.ZLevels.Systems;
using Robust.Client.Graphics;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;
using Robust.Shared.Prototypes;

namespace Content.Client.Viewport;

public sealed partial class ScalingViewport
{
    private const string ZStairPortalShaderId = "ZStairPortalComposite";

    private ShaderInstance? _zStairPortalShader;
    private SharedZStairSystem? _zStairSys;
    private readonly List<UpwardStairPortalDraw> _visibleUpperPortals = new();
    private DrawVertexUV2DColor[] _zStairPortalVertices = Array.Empty<DrawVertexUV2DColor>();

    private readonly record struct UpwardStairPortalDraw(
        Vector2 OriginWorld,
        Vector2 RightWorld,
        Vector2 ForwardWorld,
        float HalfWidth,
        float Depth,
        MapId UpperMapId);

    partial void DisposeZStairResources()
    {
        _zStairSys = null;
        _visibleUpperPortals.Clear();
    }

    /// <summary>
    /// Renders visually continuous upward stair portal insets on Deck 0 by rendering Deck +1 once into
    /// the reused <see cref="_zScratchViewport"/> and compositing all visible stairs' wall-clamped portal
    /// apertures in a single batched draw call.
    /// </summary>
    partial void RenderUpperStairPortals(IRenderHandle handle, EntityUid currentMapUid, Box2 worldBounds)
    {
        if (_viewport == null || _eye == null || _eye.Position.MapId == MapId.Nullspace)
            return;

        var zLevels = _zLevelsSys ??= _entityManager.System<SharedZLevelsSystem>();
        if (!zLevels.TryGetMapOffset(currentMapUid, 1, out var upperMapUid) ||
            !_entityManager.TryGetComponent<MapComponent>(upperMapUid, out var upperMapComp))
        {
            return;
        }

        var stairSys = _zStairSys ??= _entityManager.System<SharedZStairSystem>();
        var mapSys = _zMapSys ??= _entityManager.System<SharedMapSystem>();
        var openingCache = _zOpeningCacheSys ??= _entityManager.System<ZOpeningCacheSystem>();
        var xformSys = _zTransformSys ??= _entityManager.System<SharedTransformSystem>();

        _visibleUpperPortals.Clear();
        var currentMapId = _eye.Position.MapId;
        var eyeWorldPos = _eye.Position.Position;
        var checkOcclusion = _eye.DrawFov;

        EntityUid eyeGridUid = default;
        MapGridComponent? eyeGrid = null;
        Vector2i eyeTile = default;
        var hasEyeGrid = checkOcclusion && mapSys.TryFindGridAt(currentMapId, eyeWorldPos, out eyeGridUid, out eyeGrid);
        if (hasEyeGrid)
            eyeTile = mapSys.WorldToTile(eyeGridUid, eyeGrid!, eyeWorldPos);

        var query = _entityManager.EntityQueryEnumerator<ZStairComponent, TransformComponent>();
        while (query.MoveNext(out var uid, out var stair, out var xform))
        {
            if (stair.IsUpper || !xform.Anchored || xform.MapID != currentMapId)
                continue;

            var pos = xformSys.GetWorldPosition(xform);
            if (!worldBounds.Enlarged(stair.PortalPeekDepth + 1f).Contains(pos))
                continue;

            // Skip stairs hidden behind Deck 0 opaque walls (occluders) when FOV is active
            if (hasEyeGrid && xform.GridUid == eyeGridUid)
            {
                var stairTile = mapSys.LocalToTile(eyeGridUid, eyeGrid!, xform.Coordinates);
                if (!IsTileVisibleOnDeck(openingCache, eyeGridUid, eyeTile, stairTile))
                    continue;
            }

            if (!stairSys.TryGetUpwardStairPortal(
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

            if (upperMapId != upperMapComp.MapId)
                continue;

            _visibleUpperPortals.Add(new UpwardStairPortalDraw(origin, right, forward, halfW, depth, upperMapId));
        }

        if (_visibleUpperPortals.Count == 0)
            return;

        var vpSize = (Vector2) _viewport.Size;
        if (vpSize.X <= 0f || vpSize.Y <= 0f)
            return;

        var invVp = new Vector2(1f / vpSize.X, 1f / vpSize.Y);
        var requiredVerts = _visibleUpperPortals.Count * 6;
        if (_zStairPortalVertices.Length < requiredVerts)
            _zStairPortalVertices = new DrawVertexUV2DColor[requiredVerts];

        var vertCount = 0;
        for (var i = 0; i < _visibleUpperPortals.Count; i++)
        {
            var p = _visibleUpperPortals[i];
            var nearCenter = p.OriginWorld;
            var farCenter = p.OriginWorld + p.ForwardWorld * p.Depth;
            var halfRight = p.RightWorld * p.HalfWidth;

            var w0 = nearCenter - halfRight;
            var w1 = nearCenter + halfRight;
            var w2 = farCenter + halfRight;
            var w3 = farCenter - halfRight;

            var s0 = _viewport.WorldToLocal(w0);
            var s1 = _viewport.WorldToLocal(w1);
            var s2 = _viewport.WorldToLocal(w2);
            var s3 = _viewport.WorldToLocal(w3);

            var halfExtXSq = ((s1 - s0) * 0.5f).LengthSquared();
            var halfExtYSq = ((s3 - s0) * 0.5f).LengthSquared();
            if (halfExtXSq < 1f || halfExtYSq < 1f)
                continue;

            // Convert top-left screen-space pixel coords into OpenGL bottom-up render target UVs,
            // and store local portal aperture coords in UV2 for analytic feathering with 0 uniforms.
            var v0 = new DrawVertexUV2DColor(s0, new Vector2(s0.X * invVp.X, 1f - s0.Y * invVp.Y), Color.White)
            {
                UV2 = new Vector2(-1f, -1f),
            };
            var v1 = new DrawVertexUV2DColor(s1, new Vector2(s1.X * invVp.X, 1f - s1.Y * invVp.Y), Color.White)
            {
                UV2 = new Vector2(1f, -1f),
            };
            var v2 = new DrawVertexUV2DColor(s2, new Vector2(s2.X * invVp.X, 1f - s2.Y * invVp.Y), Color.White)
            {
                UV2 = new Vector2(1f, 1f),
            };
            var v3 = new DrawVertexUV2DColor(s3, new Vector2(s3.X * invVp.X, 1f - s3.Y * invVp.Y), Color.White)
            {
                UV2 = new Vector2(-1f, 1f),
            };

            _zStairPortalVertices[vertCount++] = v0;
            _zStairPortalVertices[vertCount++] = v1;
            _zStairPortalVertices[vertCount++] = v2;
            _zStairPortalVertices[vertCount++] = v0;
            _zStairPortalVertices[vertCount++] = v2;
            _zStairPortalVertices[vertCount++] = v3;
        }

        if (vertCount == 0)
            return;

        // Render Deck +1 ONCE into reused _zScratchViewport (Deck 0 is already composited into _viewport)
        var upperScratch = EnsureZScratchViewport();
        var upperDepth = zLevels.GetDepth(upperMapUid);
        _zAuxEye.CopyAlignedFrom(_eye, upperMapComp.MapId, upperDepth, isPrimary: false, drawParallax: false);
        upperScratch.ClearColor = new Color(0f, 0f, 0f, 0f);
        upperScratch.Eye = _zAuxEye;
        upperScratch.Render();

        var upperTexture = upperScratch.RenderTarget.Texture;
        _zStairPortalShader ??= _prototypeManager.Index<ShaderPrototype>(ZStairPortalShaderId).Instance();

        handle.RenderInRenderTarget(_viewport.RenderTarget, () =>
        {
            var screenHandle = handle.DrawingHandleScreen;
            screenHandle.UseShader(_zStairPortalShader);
            screenHandle.DrawPrimitives(
                DrawPrimitiveTopology.TriangleList,
                upperTexture,
                _zStairPortalVertices.AsSpan(0, vertCount));
            screenHandle.UseShader(null);
        }, clearColor: null);
    }

    private static bool IsTileVisibleOnDeck(ZOpeningCacheSystem openingCache, EntityUid gridUid, Vector2i fromTile, Vector2i toTile)
    {
        var x0 = fromTile.X;
        var y0 = fromTile.Y;
        var x1 = toTile.X;
        var y1 = toTile.Y;

        var dx = Math.Abs(x1 - x0);
        var dy = Math.Abs(y1 - y0);
        var sx = x0 < x1 ? 1 : -1;
        var sy = y0 < y1 ? 1 : -1;
        var err = dx - dy;

        while (x0 != x1 || y0 != y1)
        {
            if ((x0 != fromTile.X || y0 != fromTile.Y) &&
                openingCache.IsTileOccluded(gridUid, new Vector2i(x0, y0)))
            {
                return false;
            }

            var e2 = 2 * err;
            if (e2 > -dy)
            {
                err -= dy;
                x0 += sx;
            }

            if (e2 < dx)
            {
                err += dx;
                y0 += sy;
            }
        }

        return true;
    }
}
