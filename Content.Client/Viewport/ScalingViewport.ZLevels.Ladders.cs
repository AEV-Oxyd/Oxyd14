using System;
using System.Numerics;
using Content.Client._Oxyd.ZLevels.LookUp;
using Content.Client._Oxyd.ZLevels.Rendering;
using Content.Shared._Oxyd.ZLevels.Ladders;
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
    private const int ZLadderPreviewRays = 96;
    private const float ZLadderRimOuterZero = -0.07f;
    private const float ZLadderRimOuterPeak = -0.018f;
    private const float ZLadderRimCoreInward = 0.016f;
    private const float ZLadderRimInnerZero = 0.11f;
    private const float ZLadderShootRingOuterZero = -0.045f;
    private const float ZLadderShootRingOuterPeak = -0.015f;
    private const float ZLadderShootRingCoreInward = 0.015f;
    private const float ZLadderShootRingInnerZero = 0.055f;

    private static readonly Vector3 LadderUpColorScale = new(1.04f, 1.07f, 1.10f);
    private static readonly Color LadderUpRimCoreColor =
        Color.FromSrgb(new Color(0.75f, 0.96f, 1.00f, 1f)).WithAlpha(0.58f);
    private static readonly Color LadderUpRimOuterColor =
        Color.FromSrgb(new Color(0.05f, 0.12f, 0.16f, 1f)).WithAlpha(0.40f);
    private static readonly Color LadderDownRimCoreColor =
        Color.FromSrgb(new Color(0.95f, 0.84f, 0.62f, 1f)).WithAlpha(0.50f);
    private static readonly Color LadderDownRimOuterColor =
        Color.FromSrgb(new Color(0.10f, 0.08f, 0.04f, 1f)).WithAlpha(0.42f);
    private static readonly Color LadderShootRingCoreColor =
        Color.FromSrgb(new Color(0.98f, 0.22f, 0.20f, 1f)).WithAlpha(0.78f);
    private static readonly Color LadderShootRingOuterColor =
        Color.FromSrgb(new Color(0.22f, 0.03f, 0.03f, 1f)).WithAlpha(0.45f);

    private SharedZLadderSystem? _zLadderSys;
    private ShaderInstance? _zLadderPreviewShader;
    private readonly Vector2[] _zLadderFarWorld = new Vector2[ZLadderPreviewRays];
    private readonly Vector2[] _zLadderShootWorld = new Vector2[ZLadderPreviewRays];
    private readonly float[] _zLadderRayDist = new float[ZLadderPreviewRays];
    private readonly float[] _zLadderOpenAir = new float[ZLadderPreviewRays];
    private DrawVertexUV2DColor[] _zLadderFanVertices = new DrawVertexUV2DColor[ZLadderPreviewRays * 3];
    private DrawVertexUV2DColor[] _zLadderRimVertices = new DrawVertexUV2DColor[ZLadderPreviewRays * 18];
    private DrawVertexUV2DColor[] _zLadderShootRingVertices = new DrawVertexUV2DColor[ZLadderPreviewRays * 18];

    // Cached ladder raycast + vertex buffers to avoid 96 raycasts + ~1200 WorldToLocal calls every frame
    private bool _zLadderRayCacheValid;
    private Vector2 _zLadderRayCacheWorldPos;
    private EntityUid _zLadderRayCacheTargetGrid;
    private float _zLadderRayCacheRadius;
    private float _zLadderRayCacheTileSize;
    private int _zLadderRayCacheGridRev;
    private Matrix3x2 _zLadderRayCacheInvMatrix;
    private Box2 _zLadderCachedPreviewBox;
    private int _zLadderRayVersion;

    private int _zLadderVertCacheVersion = -1;
    private int _zLadderVertCacheDeltaZ;
    private Matrix3x2 _zLadderVertCacheMatrix;
    private int _zLadderCachedFanVerts;
    private int _zLadderCachedRimVerts;
    private int _zLadderCachedShootRingVerts;

    partial void DisposeZLadderResources()
    {
        _zLadderPreviewShader?.Dispose();
        _zLadderPreviewShader = null;
        _zLadderSys = null;
        _zLadderRayCacheValid = false;
        _zLadderVertCacheVersion = -1;
    }

    /// <summary>
    /// Renders a wall-clipped 3-tile radial preview of the adjacent deck (<c>z + 1</c> or <c>z - 1</c>)
    /// whenever the local player is standing on/at a linked <see cref="ZLadderComponent"/>.
    /// Zero GPU/CPU cost when the local player is not at a ladder.
    /// </summary>
    partial void RenderLadderPreview(
        IRenderHandle handle,
        EntityUid currentMapUid,
        bool hasReusableDeckNeg1,
        ZCropRegion reusableDeckNeg1Crop)
    {
        if (_viewport == null || _eye == null || _eye.Position.MapId == MapId.Nullspace)
            return;

        var lookUpSys = _zLookUpSys ??= _entityManager.System<ClientZLookUpSystem>();
        if (lookUpSys.IsViewportLookingUp(_eye.Position.MapId))
            return;

        if (_entityManager.Count<ZLadderComponent>() == 0)
            return;

        if (_playerManager.LocalEntity is not { Valid: true } localPlayer)
            return;

        var ladderSys = _zLadderSys ??= _entityManager.System<SharedZLadderSystem>();
        if (!ladderSys.TryGetActiveLadderPreview(localPlayer, out var info))
            return;

        // Only render preview for the viewport currently showing the player's own map.
        if (!_entityManager.TryGetComponent<TransformComponent>(localPlayer, out var playerXform) ||
            playerXform.MapID != _eye.Position.MapId)
        {
            return;
        }

        var openingCache = _zOpeningCacheSys ??= _entityManager.System<ZOpeningCacheSystem>();
        var xformSys = _zTransformSys ??= _entityManager.System<SharedTransformSystem>();

        MapGridComponent? targetGrid = null;
        var hasTargetGrid = info.TargetGridUid.IsValid() &&
                            _entityManager.TryGetComponent(info.TargetGridUid, out targetGrid) &&
                            targetGrid.TileSize > 0f;
        var targetCache = hasTargetGrid ? openingCache.EnsureCache(info.TargetGridUid, targetGrid!) : null;
        var targetInvMatrix = hasTargetGrid ? xformSys.GetInvWorldMatrix(info.TargetGridUid) : Matrix3x2.Identity;
        var tileSize = hasTargetGrid ? targetGrid!.TileSize : 1f;
        var targetRev = targetCache?.Revision ?? 0;

        if (!_zLadderRayCacheValid ||
            _zLadderRayCacheTargetGrid != info.TargetGridUid ||
            _zLadderRayCacheGridRev != targetRev ||
            MathF.Abs(_zLadderRayCacheRadius - info.Radius) > 1e-4f ||
            MathF.Abs(_zLadderRayCacheTileSize - tileSize) > 1e-4f ||
            Vector2.DistanceSquared(_zLadderRayCacheWorldPos, info.LadderWorldPos) > 1e-6f ||
            _zLadderRayCacheInvMatrix != targetInvMatrix)
        {
            var minX = info.LadderWorldPos.X;
            var minY = info.LadderWorldPos.Y;
            var maxX = info.LadderWorldPos.X;
            var maxY = info.LadderWorldPos.Y;

            var shootRadiusWorld = SharedZLadderSystem.LadderShootRadius * tileSize;
            var chunkCache = StairOccluderChunkCache.Create();
            var originLocal = targetCache != null ? Vector2.Transform(info.LadderWorldPos, targetInvMatrix) : Vector2.Zero;

            const float angleStep = MathF.Tau / ZLadderPreviewRays;
            for (var i = 0; i < ZLadderPreviewRays; i++)
            {
                var angle = i * angleStep;
                var dirWorld = new Vector2(MathF.Cos(angle), MathF.Sin(angle));

                var rayDist = info.Radius;
                var hitWall = false;
                if (targetCache != null)
                {
                    var dirLocal = Vector2.TransformNormal(dirWorld, targetInvMatrix);
                    var len = dirLocal.Length();
                    if (len > 1e-6f)
                    {
                        dirLocal /= len;
                        rayDist = SharedZStairSystem.RayCastTargetDeckWallLocal(
                            targetCache,
                            tileSize,
                            originLocal,
                            dirLocal,
                            info.Radius,
                            ref chunkCache,
                            out hitWall);
                    }
                }

                var farWorld = info.LadderWorldPos + dirWorld * rayDist;
                _zLadderFarWorld[i] = farWorld;
                _zLadderShootWorld[i] = info.LadderWorldPos + dirWorld * MathF.Min(rayDist, shootRadiusWorld);
                _zLadderRayDist[i] = rayDist;
                _zLadderOpenAir[i] = hitWall ? 0f : 1f;

                if (farWorld.X < minX) minX = farWorld.X;
                if (farWorld.Y < minY) minY = farWorld.Y;
                if (farWorld.X > maxX) maxX = farWorld.X;
                if (farWorld.Y > maxY) maxY = farWorld.Y;
            }

            _zLadderCachedPreviewBox = new Box2(minX, minY, maxX, maxY).Enlarged(0.35f);
            _zLadderRayCacheValid = true;
            _zLadderRayCacheWorldPos = info.LadderWorldPos;
            _zLadderRayCacheTargetGrid = info.TargetGridUid;
            _zLadderRayCacheRadius = info.Radius;
            _zLadderRayCacheTileSize = tileSize;
            _zLadderRayCacheGridRev = targetRev;
            _zLadderRayCacheInvMatrix = targetInvMatrix;
            _zLadderRayVersion++;
        }

        var previewWorldBox = _zLadderCachedPreviewBox;

        Texture auxTexture;
        ZCropRegion crop;

        var worldToLocal = _viewport.GetWorldToLocalMatrix();

        // Reuse Deck -1's aux target if it already covers the full ladder preview box!
        var canReuseNeg1 = false;
        if (info.DeltaZ == -1 && hasReusableDeckNeg1 && _zAuxViewport != null)
        {
            var p0 = Vector2.Transform(previewWorldBox.BottomLeft, worldToLocal);
            var p1 = Vector2.Transform(previewWorldBox.TopRight, worldToLocal);
            var bx0 = MathF.Min(p0.X, p1.X);
            var by0 = MathF.Min(p0.Y, p1.Y);
            var bx1 = MathF.Max(p0.X, p1.X);
            var by1 = MathF.Max(p0.Y, p1.Y);
            if (bx0 >= reusableDeckNeg1Crop.LeftPx &&
                by0 >= reusableDeckNeg1Crop.TopPx &&
                bx1 <= reusableDeckNeg1Crop.LeftPx + reusableDeckNeg1Crop.CoverWidthPx &&
                by1 <= reusableDeckNeg1Crop.TopPx + reusableDeckNeg1Crop.CoverHeightPx)
            {
                canReuseNeg1 = true;
            }
        }

        if (canReuseNeg1)
        {
            auxTexture = _zAuxViewport!.RenderTarget.Texture;
            crop = reusableDeckNeg1Crop;
        }
        else if (TryReuseCachedStairAux(ZStairAuxCacheKind.Ladder, info.TargetMapId, previewWorldBox, out crop))
        {
            auxTexture = _zStairAuxViewport!.RenderTarget.Texture;
        }
        else
        {
            var downscale = ComputeAuxDownscaleFactor();
            if (!TryComputeZCropRegion(previewWorldBox, downscale, _zStairAuxViewport?.Size ?? Vector2i.Zero, ref _zStairShrinkStartTime, out crop))
                return;

            var auxVp = EnsureZAuxViewport(ref _zStairAuxViewport, crop.AuxSize, crop.AuxRenderScale, "zlevels-stair-aux");
            _zAuxEye.CopyAlignedCroppedFrom(
                _eye,
                info.TargetMapId,
                info.TargetDepth,
                crop.CropCenterWorld,
                isPrimary: false,
                drawParallax: false);
            auxVp.ClearColor = new Color(0f, 0f, 0f, 0f);
            auxVp.Eye = _zAuxEye;
            ZLevelRenderContext.ActiveLightSource = null;
            auxVp.Render();
            StoreStairAuxCache(ZStairAuxCacheKind.Ladder, info.TargetMapId, crop);
            auxTexture = auxVp.RenderTarget.Texture;
        }

        if (crop.CoverWidthPx <= 0 || crop.CoverHeightPx <= 0)
            return;

        if (_zLadderVertCacheVersion != _zLadderRayVersion ||
            _zLadderVertCacheDeltaZ != info.DeltaZ ||
            _zLadderVertCacheMatrix != worldToLocal)
        {
            // Build radial triangle fan centered at the ladder
            var centerScreen = Vector2.Transform(info.LadderWorldPos, worldToLocal);
            var fanColor = new Color(1f, 1f, 1f, 0.94f);
            var fanVerts = 0;

            for (var i = 0; i < ZLadderPreviewRays; i++)
            {
                var next = (i + 1) % ZLadderPreviewRays;
                var s0 = Vector2.Transform(_zLadderFarWorld[i], worldToLocal);
                var s1 = Vector2.Transform(_zLadderFarWorld[next], worldToLocal);

                // UV.x = 1.0 (full interior), UV.y = openAirEnd, UV2.x = 1.0 (no center fade), UV2.y = dist inward from outer edge
                var vCenter = new DrawVertexUV2DColor(centerScreen, new Vector2(1f, (_zLadderOpenAir[i] + _zLadderOpenAir[next]) * 0.5f), fanColor)
                {
                    UV2 = new Vector2(1f, (_zLadderRayDist[i] + _zLadderRayDist[next]) * 0.5f),
                };
                var v0 = new DrawVertexUV2DColor(s0, new Vector2(1f, _zLadderOpenAir[i]), fanColor)
                {
                    UV2 = new Vector2(1f, 0f),
                };
                var v1 = new DrawVertexUV2DColor(s1, new Vector2(1f, _zLadderOpenAir[next]), fanColor)
                {
                    UV2 = new Vector2(1f, 0f),
                };

                _zLadderFanVertices[fanVerts++] = vCenter;
                _zLadderFanVertices[fanVerts++] = v0;
                _zLadderFanVertices[fanVerts++] = v1;
            }

            // Build outer perimeter highlight ribbon
            var rimCore = info.DeltaZ > 0 ? LadderUpRimCoreColor : LadderDownRimCoreColor;
            var rimOuter = info.DeltaZ > 0 ? LadderUpRimOuterColor : LadderDownRimOuterColor;
            var rimCoreZero = rimCore.WithAlpha(0f);
            var rimOuterZero = rimOuter.WithAlpha(0f);
            var rimVerts = 0;

            for (var i = 0; i < ZLadderPreviewRays; i++)
            {
                var next = (i + 1) % ZLadderPreviewRays;
                var p0 = _zLadderFarWorld[i];
                var p1 = _zLadderFarWorld[next];

                var in0 = info.LadderWorldPos - p0;
                var in0Len = in0.Length();
                in0 = in0Len > 1e-5f ? in0 / in0Len : Vector2.UnitY;

                var in1 = info.LadderWorldPos - p1;
                var in1Len = in1.Length();
                in1 = in1Len > 1e-5f ? in1 / in1Len : Vector2.UnitY;

                var a0 = Vector2.Transform(p0 + in0 * ZLadderRimOuterZero, worldToLocal);
                var a1 = Vector2.Transform(p0 + in0 * ZLadderRimOuterPeak, worldToLocal);
                var a2 = Vector2.Transform(p0 + in0 * ZLadderRimCoreInward, worldToLocal);
                var a3 = Vector2.Transform(p0 + in0 * ZLadderRimInnerZero, worldToLocal);

                var b0 = Vector2.Transform(p1 + in1 * ZLadderRimOuterZero, worldToLocal);
                var b1 = Vector2.Transform(p1 + in1 * ZLadderRimOuterPeak, worldToLocal);
                var b2 = Vector2.Transform(p1 + in1 * ZLadderRimCoreInward, worldToLocal);
                var b3 = Vector2.Transform(p1 + in1 * ZLadderRimInnerZero, worldToLocal);

                EmitLadderQuad(_zLadderRimVertices, ref rimVerts, a0, b0, b1, a1, rimOuterZero, rimOuterZero, rimOuter, rimOuter);
                EmitLadderQuad(_zLadderRimVertices, ref rimVerts, a1, b1, b2, a2, rimOuter, rimOuter, rimCore, rimCore);
                EmitLadderQuad(_zLadderRimVertices, ref rimVerts, a2, b2, b3, a3, rimCore, rimCore, rimCoreZero, rimCoreZero);
            }

            // Build inner red 3x3 shooting-zone ring (radius 1.5 tiles, wall-clipped on the target deck)
            var shootCore = LadderShootRingCoreColor;
            var shootOuter = LadderShootRingOuterColor;
            var shootCoreZero = shootCore.WithAlpha(0f);
            var shootOuterZero = shootOuter.WithAlpha(0f);
            var shootRingVerts = 0;

            for (var i = 0; i < ZLadderPreviewRays; i++)
            {
                var next = (i + 1) % ZLadderPreviewRays;
                var p0 = _zLadderShootWorld[i];
                var p1 = _zLadderShootWorld[next];

                var in0 = info.LadderWorldPos - p0;
                var in0Len = in0.Length();
                in0 = in0Len > 1e-5f ? in0 / in0Len : Vector2.UnitY;

                var in1 = info.LadderWorldPos - p1;
                var in1Len = in1.Length();
                in1 = in1Len > 1e-5f ? in1 / in1Len : Vector2.UnitY;

                var a0 = Vector2.Transform(p0 + in0 * ZLadderShootRingOuterZero, worldToLocal);
                var a1 = Vector2.Transform(p0 + in0 * ZLadderShootRingOuterPeak, worldToLocal);
                var a2 = Vector2.Transform(p0 + in0 * ZLadderShootRingCoreInward, worldToLocal);
                var a3 = Vector2.Transform(p0 + in0 * ZLadderShootRingInnerZero, worldToLocal);

                var b0 = Vector2.Transform(p1 + in1 * ZLadderShootRingOuterZero, worldToLocal);
                var b1 = Vector2.Transform(p1 + in1 * ZLadderShootRingOuterPeak, worldToLocal);
                var b2 = Vector2.Transform(p1 + in1 * ZLadderShootRingCoreInward, worldToLocal);
                var b3 = Vector2.Transform(p1 + in1 * ZLadderShootRingInnerZero, worldToLocal);

                EmitLadderQuad(_zLadderShootRingVertices, ref shootRingVerts, a0, b0, b1, a1, shootOuterZero, shootOuterZero, shootOuter, shootOuter);
                EmitLadderQuad(_zLadderShootRingVertices, ref shootRingVerts, a1, b1, b2, a2, shootOuter, shootOuter, shootCore, shootCore);
                EmitLadderQuad(_zLadderShootRingVertices, ref shootRingVerts, a2, b2, b3, a3, shootCore, shootCore, shootCoreZero, shootCoreZero);
            }

            _zLadderCachedFanVerts = fanVerts;
            _zLadderCachedRimVerts = rimVerts;
            _zLadderCachedShootRingVerts = shootRingVerts;
            _zLadderVertCacheVersion = _zLadderRayVersion;
            _zLadderVertCacheDeltaZ = info.DeltaZ;
            _zLadderVertCacheMatrix = worldToLocal;
        }

        var drawFanVerts = _zLadderCachedFanVerts;
        var drawRimVerts = _zLadderCachedRimVerts;
        var drawShootRingVerts = _zLadderCachedShootRingVerts;

        var colorScale = info.DeltaZ > 0
            ? LadderUpColorScale
            : new Vector3(ComputeLinearDarkenScale(_zDarkenAlpha, 1));

        _zLadderPreviewShader ??= _prototypeManager.Index<ShaderPrototype>(ZStairPortalShaderId).InstanceUnique();
        var glOriginX = (float) crop.LeftPx;
        var glOriginY = (float) (_viewport.Size.Y - (crop.TopPx + crop.CoverHeightPx));
        _zLadderPreviewShader.SetParameter("portalTexOriginPx", new Vector2(glOriginX, glOriginY));
        _zLadderPreviewShader.SetParameter("invPortalTexSize", new Vector2(1f / crop.CoverWidthPx, 1f / crop.CoverHeightPx));
        _zLadderPreviewShader.SetParameter("portalColorScale", colorScale);

        var activeShader = _zLadderPreviewShader;
        handle.RenderInRenderTarget(_viewport.RenderTarget, () =>
        {
            var screen = handle.DrawingHandleScreen;
            screen.SetTransform(Matrix3x2.Identity);
            screen.UseShader(activeShader);
            screen.DrawPrimitives(
                DrawPrimitiveTopology.TriangleList,
                auxTexture,
                _zLadderFanVertices.AsSpan(0, drawFanVerts));
            screen.UseShader(null);

            screen.DrawPrimitives(
                DrawPrimitiveTopology.TriangleList,
                Texture.White,
                _zLadderRimVertices.AsSpan(0, drawRimVerts));

            screen.DrawPrimitives(
                DrawPrimitiveTopology.TriangleList,
                Texture.White,
                _zLadderShootRingVertices.AsSpan(0, drawShootRingVerts));
        }, clearColor: null);
    }

    private static void EmitLadderQuad(
        DrawVertexUV2DColor[] buffer,
        ref int vertCount,
        Vector2 p0,
        Vector2 p1,
        Vector2 p2,
        Vector2 p3,
        Color c0,
        Color c1,
        Color c2,
        Color c3)
    {
        var v0 = new DrawVertexUV2DColor(p0, Vector2.Zero, c0);
        var v1 = new DrawVertexUV2DColor(p1, Vector2.Zero, c1);
        var v2 = new DrawVertexUV2DColor(p2, Vector2.Zero, c2);
        var v3 = new DrawVertexUV2DColor(p3, Vector2.Zero, c3);

        buffer[vertCount++] = v0;
        buffer[vertCount++] = v1;
        buffer[vertCount++] = v2;
        buffer[vertCount++] = v0;
        buffer[vertCount++] = v2;
        buffer[vertCount++] = v3;
    }
}
