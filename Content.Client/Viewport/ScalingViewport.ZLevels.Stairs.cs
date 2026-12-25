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
    private readonly List<UpwardStairPortalDraw> _visibleUpperPortals = new();

    private readonly record struct UpwardStairPortalDraw(
        Vector2 OriginWorld,
        Vector2 RightWorld,
        Vector2 ForwardWorld,
        float HalfWidth,
        float Depth,
        MapId UpperMapId);

    /// <summary>
    /// Renders visually continuous upward stair portal insets on Deck 0 by rendering Deck +1 once into
    /// lazily allocated <see cref="_zUpperScratchViewport"/> and compositing each visible stair's
    /// wall-clamped portal aperture masked against Deck 0's preserved <paramref name="deckZeroFovTarget"/>.
    /// </summary>
    partial void RenderUpperStairPortals(IRenderHandle handle, EntityUid currentMapUid, IRenderTexture deckZeroFovTarget)
    {
        if (_viewport == null || _eye == null || _eye.Position.MapId == MapId.Nullspace)
            return;

        var stairSys = _entityManager.System<SharedZStairSystem>();
        var zLevels = _entityManager.System<SharedZLevelsSystem>();

        if (!zLevels.TryGetMapOffset(currentMapUid, 1, out var upperMapUid) ||
            !_entityManager.TryGetComponent<MapComponent>(upperMapUid, out var upperMapComp))
        {
            return;
        }

        _visibleUpperPortals.Clear();
        var worldBounds = ComputeViewportWorldBox(_eye, _viewport);
        var currentMapId = _eye.Position.MapId;
        var xformSys = _entityManager.System<SharedTransformSystem>();

        var query = _entityManager.EntityQueryEnumerator<ZStairComponent, TransformComponent>();
        while (query.MoveNext(out var uid, out var stair, out var xform))
        {
            if (stair.IsUpper || !xform.Anchored || xform.MapID != currentMapId)
                continue;

            var pos = xformSys.GetWorldPosition(xform);
            if (!worldBounds.Enlarged(stair.PortalPeekDepth + 1f).Contains(pos))
                continue;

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

        // Render Deck +1 ONCE into lazily allocated _zUpperScratchViewport (leaving Deck 0's FovRenderTarget intact!)
        var upperScratch = EnsureZUpperScratchViewport();
        var upperDepth = zLevels.GetDepth(upperMapUid);
        _zAuxEye.CopyAlignedFrom(_eye, upperMapComp.MapId, upperDepth, isPrimary: false, drawParallax: false);
        upperScratch.ClearColor = new Color(0f, 0f, 0f, 0f);
        upperScratch.Eye = _zAuxEye;
        upperScratch.Render();

        _zStairPortalShader ??= _prototypeManager.Index<ShaderPrototype>(ZStairPortalShaderId).Instance();
        var vpSize = (Vector2) _viewport.Size;
        if (vpSize.X <= 0f || vpSize.Y <= 0f)
            return;

        var invVp = new Vector2(1f / vpSize.X, 1f / vpSize.Y);
        var upperTexture = upperScratch.RenderTarget.Texture;
        var fovTexture = deckZeroFovTarget.Texture;

        handle.RenderInRenderTarget(_viewport.RenderTarget, () =>
        {
            var screenHandle = handle.DrawingHandleScreen;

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

                var centerPx = (s0 + s1 + s2 + s3) * 0.25f;
                var rightVecPx = (s1 - s0) * 0.5f;
                var forwardVecPx = (s3 - s0) * 0.5f;
                var halfExtX = rightVecPx.Length();
                var halfExtY = forwardVecPx.Length();
                if (halfExtX < 1f || halfExtY < 1f)
                    continue;

                var rightDirPx = rightVecPx / halfExtX;
                var forwardDirPx = forwardVecPx / halfExtY;

                _zStairPortalShader.SetParameter("fovTex", fovTexture);
                _zStairPortalShader.SetParameter("portalCenterPx", centerPx);
                _zStairPortalShader.SetParameter("portalRightDir", rightDirPx);
                _zStairPortalShader.SetParameter("portalForwardDir", forwardDirPx);
                _zStairPortalShader.SetParameter("portalHalfExtents", new Vector2(halfExtX, halfExtY));
                _zStairPortalShader.SetParameter("viewportSize", vpSize);

                var verts = new DrawVertexUV2D[6]
                {
                    new(s0, s0 * invVp),
                    new(s1, s1 * invVp),
                    new(s2, s2 * invVp),
                    new(s0, s0 * invVp),
                    new(s2, s2 * invVp),
                    new(s3, s3 * invVp),
                };

                screenHandle.UseShader(_zStairPortalShader);
                screenHandle.DrawPrimitives(DrawPrimitiveTopology.TriangleList, upperTexture, verts, Color.White);
                screenHandle.UseShader(null);
            }
        }, clearColor: null);
    }
}
