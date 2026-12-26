using System;
using System.Collections.Generic;
using System.Numerics;
using Content.Client._Oxyd.ZLevels.Rendering;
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
    private const int ZStairPortalSlices = 64;

    private static readonly Vector3 UpwardPortalColorScale = new(1.03f, 1.05f, 1.08f);

    private ShaderInstance? _zUpwardPortalShader;
    private ShaderInstance? _zDownwardPortalShader;
    private SharedZStairSystem? _zStairSys;
    private readonly List<StairPortalDraw> _visibleUpwardPortals = new();
    private readonly List<StairPortalDraw> _visibleDownwardPortals = new();
    private readonly List<StairPortalRaySample> _zStairRaySamples = new(256);
    private DrawVertexUV2DColor[] _zStairPortalVertices = Array.Empty<DrawVertexUV2DColor>();
    private EntityUid _cachedUpperStairMapUid;
    private MapId _cachedUpperStairMapId;
    private EntityUid _cachedLowerStairMapUid;
    private MapId _cachedLowerStairMapId;

    private readonly record struct StairPortalRaySample(
        Vector2 NearWorld,
        Vector2 FarWorld,
        float RayLength,
        float SideParam,
        float OpenAirEnd);

    private readonly record struct StairPortalDraw(
        int SampleOffset,
        int SampleCount,
        float VisibilityAlpha,
        Box2 WorldBounds);

    partial void DisposeZStairResources()
    {
        _zUpwardPortalShader?.Dispose();
        _zUpwardPortalShader = null;

        _zDownwardPortalShader?.Dispose();
        _zDownwardPortalShader = null;

        _zStairSys = null;
        _visibleUpwardPortals.Clear();
        _visibleDownwardPortals.Clear();
        _zStairRaySamples.Clear();
    }

    /// <summary>
    /// Collects all visible upward (<c>!IsUpper</c> -> Deck <c>+1</c>) and downward (<c>IsUpper</c> -> Deck <c>-1</c>)
    /// viewer-oriented perspective cone stair portals on the current deck in a single entity query pass,
    /// raycasting each cone against target-deck walls/occluders so walls clip vision accurately.
    /// </summary>
    partial void CollectVisibleStairPortals(EntityUid currentMapUid, Box2 worldBounds)
    {
        _visibleUpwardPortals.Clear();
        _visibleDownwardPortals.Clear();
        _zStairRaySamples.Clear();
        _cachedUpperStairMapUid = EntityUid.Invalid;
        _cachedUpperStairMapId = MapId.Nullspace;
        _cachedLowerStairMapUid = EntityUid.Invalid;
        _cachedLowerStairMapId = MapId.Nullspace;

        if (_viewport == null || _eye == null || _eye.Position.MapId == MapId.Nullspace)
            return;

        var zLevels = _zLevelsSys ??= _entityManager.System<SharedZLevelsSystem>();
        MapComponent? upperMapComp = null;
        MapComponent? lowerMapComp = null;
        var hasUpperMap = zLevels.TryGetMapOffset(currentMapUid, 1, out var upperMapUid) &&
                          _entityManager.TryGetComponent(upperMapUid, out upperMapComp);
        var hasLowerMap = zLevels.TryGetMapOffset(currentMapUid, -1, out var lowerMapUid) &&
                          _entityManager.TryGetComponent(lowerMapUid, out lowerMapComp);
        if (!hasUpperMap && !hasLowerMap)
            return;

        if (hasUpperMap)
        {
            _cachedUpperStairMapUid = upperMapUid;
            _cachedUpperStairMapId = upperMapComp!.MapId;
        }

        if (hasLowerMap)
        {
            _cachedLowerStairMapUid = lowerMapUid;
            _cachedLowerStairMapId = lowerMapComp!.MapId;
        }

        var stairSys = _zStairSys ??= _entityManager.System<SharedZStairSystem>();
        var mapSys = _zMapSys ??= _entityManager.System<SharedMapSystem>();
        var openingCache = _zOpeningCacheSys ??= _entityManager.System<ZOpeningCacheSystem>();
        var xformSys = _zTransformSys ??= _entityManager.System<SharedTransformSystem>();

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
            if (!xform.Anchored || xform.MapID != currentMapId)
                continue;

            if (stair.IsUpper)
            {
                if (!hasLowerMap)
                    continue;
            }
            else if (!hasUpperMap)
            {
                continue;
            }

            var pos = xformSys.GetWorldPosition(xform);
            if (!worldBounds.Enlarged(stair.PortalPeekDepth + 1.5f).Contains(pos))
                continue;

            // Skip stairs hidden behind Deck 0 opaque walls (occluders) when FOV is active
            if (hasEyeGrid && xform.GridUid == eyeGridUid)
            {
                var stairTile = mapSys.LocalToTile(eyeGridUid, eyeGrid!, xform.Coordinates);
                if (!IsTileVisibleOnDeck(openingCache, eyeGridUid, eyeTile, stairTile))
                    continue;
            }

            if (!stairSys.TryComputeStairPortalFrustum((uid, stair), eyeWorldPos, out var frustum))
                continue;

            var expectedTargetMap = stair.IsUpper ? _cachedLowerStairMapId : _cachedUpperStairMapId;
            if (frustum.TargetMapId != expectedTargetMap)
                continue;

            var portalDraw = BuildClippedStairPortalDraw(frustum, openingCache, xformSys);
            if (portalDraw.SampleCount < 2)
                continue;

            if (stair.IsUpper)
                _visibleDownwardPortals.Add(portalDraw);
            else
                _visibleUpwardPortals.Add(portalDraw);
        }
    }

    private StairPortalDraw BuildClippedStairPortalDraw(
        in StairPortalFrustum frustum,
        ZOpeningCacheSystem openingCache,
        SharedTransformSystem xformSys)
    {
        var sampleOffset = _zStairRaySamples.Count;
        var sampleCount = ZStairPortalSlices + 1;

        MapGridComponent? targetGrid = null;
        var hasTargetGrid = frustum.TargetGridUid.IsValid() &&
                            _entityManager.TryGetComponent(frustum.TargetGridUid, out targetGrid) &&
                            targetGrid.TileSize > 0f;
        var targetCache = hasTargetGrid ? openingCache.EnsureCache(frustum.TargetGridUid, targetGrid!) : null;
        var targetInvMatrix = hasTargetGrid ? xformSys.GetInvWorldMatrix(frustum.TargetGridUid) : Matrix3x2.Identity;
        var tileSize = hasTargetGrid ? targetGrid!.TileSize : 1f;

        var minX = float.PositiveInfinity;
        var minY = float.PositiveInfinity;
        var maxX = float.NegativeInfinity;
        var maxY = float.NegativeInfinity;

        var invSlices = 1f / ZStairPortalSlices;
        for (var i = 0; i < sampleCount; i++)
        {
            var u = i * invSlices;
            var sideParam = 2f * u - 1f;
            var angle = MathHelper.Lerp(frustum.LeftAngle, frustum.RightAngle, u);
            var cosA = MathF.Cos(angle);
            var sinA = MathF.Sin(angle);

            var nearWorld = frustum.OriginWorld + frustum.RightWorld * (sideParam * frustum.HalfWidth);
            var rayDirWorld = frustum.ForwardWorld * cosA + frustum.RightWorld * sinA;

            var rayDist = frustum.MaxRange;
            var hitWall = false;
            if (targetCache != null)
            {
                var originLocal = Vector2.Transform(nearWorld, targetInvMatrix);
                var dirLocal = Vector2.TransformNormal(rayDirWorld, targetInvMatrix);
                var dirLen = dirLocal.Length();
                if (dirLen > 1e-6f)
                {
                    dirLocal /= dirLen;
                    rayDist = SharedZStairSystem.RayCastTargetDeckWallLocal(
                        targetCache,
                        tileSize,
                        originLocal,
                        dirLocal,
                        frustum.MaxRange,
                        out hitWall);
                }
            }

            var farWorld = nearWorld + rayDirWorld * rayDist;

            AccumulatePoint(nearWorld, ref minX, ref minY, ref maxX, ref maxY);
            AccumulatePoint(farWorld, ref minX, ref minY, ref maxX, ref maxY);

            _zStairRaySamples.Add(new StairPortalRaySample(
                nearWorld,
                farWorld,
                rayDist,
                sideParam,
                hitWall ? 0f : 1f));
        }

        return new StairPortalDraw(
            sampleOffset,
            sampleCount,
            frustum.VisibilityAlpha,
            new Box2(minX, minY, maxX, maxY));
    }

    partial void ExtendWorldBoxWithDownwardStairPortals(ref Box2 worldBox)
    {
        if (_visibleDownwardPortals.Count == 0)
            return;

        if (TryComputeStairPortalsWorldBox(_visibleDownwardPortals, out var portalBox))
            worldBox = worldBox.Union(portalBox);
    }

    /// <summary>
    /// Renders visually continuous bidirectional dynamic-cone stair portal insets on Deck 0:
    /// downward portals (<c>IsUpper</c> -> Deck <c>-1</c>, reusing <see cref="_zAuxViewport"/> when Deck <c>-1</c>
    /// was already rendered in the lower-deck stack for 0 extra render passes) and upward portals
    /// (<c>!IsUpper</c> -> Deck <c>+1</c>, rendered into a tight-cropped 1x-scale <see cref="_zStairAuxViewport"/>).
    /// </summary>
    partial void RenderStairPortals(
        IRenderHandle handle,
        EntityUid currentMapUid,
        bool hasReusableDeckNeg1,
        ZCropRegion reusableDeckNeg1Crop)
    {
        if (_viewport == null || _eye == null || _eye.Position.MapId == MapId.Nullspace)
            return;

        if (_visibleDownwardPortals.Count == 0 && _visibleUpwardPortals.Count == 0)
            return;

        var zLevels = _zLevelsSys ??= _entityManager.System<SharedZLevelsSystem>();
        var downscale = ComputeAuxDownscaleFactor();
        var currentLightingActive = IsDeckLightingActive(currentMapUid, _eye);
        var currentLightSize = _viewport.LightRenderTarget.Size;
        var canTransmitFromCurrent = currentLightingActive && currentLightSize.X > 0 && currentLightSize.Y > 0;
        var currentWorldToLocal = Matrix3x2.Identity;
        Texture? currentSubtractTex = null;
        if (canTransmitFromCurrent)
        {
            var lightScale = currentLightSize / (Vector2) _viewport.Size;
            currentWorldToLocal = _viewport.LightRenderTarget.GetWorldToLocalMatrix(
                _eye,
                _viewport.RenderScale * lightScale);
            if (_overlayManager.TryGetOverlay<ZLightTransmissionOverlay>(out var zLightOverlay))
            {
                zLightOverlay.TryGetTransmittedTexture(
                    _viewport,
                    _eye.Position.MapId,
                    requireUpwardOnly: true,
                    out currentSubtractTex);
            }
        }

        // 1) Downward stair portals (standing on upper deck looking DOWN into Deck -1)
        if (_visibleDownwardPortals.Count > 0 && _cachedLowerStairMapUid.IsValid())
        {
            var darkenScale = ComputeLinearDarkenScale(_zDarkenAlpha, 1);
            var downwardColorScale = new Vector3(darkenScale, darkenScale, darkenScale);

            if (hasReusableDeckNeg1 && _zAuxViewport != null)
            {
                // Deck -1 was just rendered into _zAuxViewport covering reusableDeckNeg1Crop (including these portals)!
                CompositeStairPortalBatch(
                    handle,
                    _visibleDownwardPortals,
                    _zAuxViewport.RenderTarget.Texture,
                    reusableDeckNeg1Crop,
                    ref _zDownwardPortalShader,
                    downwardColorScale);
            }
            else if (TryComputeStairPortalsWorldBox(_visibleDownwardPortals, out var downWorldBox) &&
                     TryComputeZCropRegion(downWorldBox, downscale, _zStairAuxViewport?.Size ?? Vector2i.Zero, out var downCrop))
            {
                var stairAux = EnsureZAuxViewport(ref _zStairAuxViewport, downCrop.AuxSize, downCrop.AuxRenderScale, "zlevels-stair-aux");
                var lowerDepth = zLevels.GetDepth(_cachedLowerStairMapUid);
                _zAuxEye.CopyAlignedCroppedFrom(
                    _eye,
                    _cachedLowerStairMapId,
                    lowerDepth,
                    downCrop.CropCenterWorld,
                    isPrimary: false,
                    drawParallax: false);
                stairAux.ClearColor = new Color(0f, 0f, 0f, 0f);
                stairAux.Eye = _zAuxEye;

                ZLevelRenderContext.ActiveLightSource = canTransmitFromCurrent
                    ? new ZLightTransmissionSource(
                        currentMapUid,
                        _eye.Position.MapId,
                        _viewport.LightRenderTarget.Texture,
                        currentSubtractTex,
                        currentWorldToLocal,
                        currentLightSize,
                        DepthSteps: 1,
                        IsDownwardFromAbove: true)
                    : null;
                try
                {
                    stairAux.Render();
                }
                finally
                {
                    ZLevelRenderContext.ActiveLightSource = null;
                }

                CompositeStairPortalBatch(
                    handle,
                    _visibleDownwardPortals,
                    stairAux.RenderTarget.Texture,
                    downCrop,
                    ref _zDownwardPortalShader,
                    downwardColorScale);
            }
        }

        // 2) Upward stair portals (standing on lower deck looking UP into Deck +1)
        if (_visibleUpwardPortals.Count > 0 && _cachedUpperStairMapUid.IsValid() &&
            TryComputeStairPortalsWorldBox(_visibleUpwardPortals, out var upWorldBox) &&
            TryComputeZCropRegion(upWorldBox, downscale, _zStairAuxViewport?.Size ?? Vector2i.Zero, out var upCrop))
        {
            var stairAux = EnsureZAuxViewport(ref _zStairAuxViewport, upCrop.AuxSize, upCrop.AuxRenderScale, "zlevels-stair-aux");
            var upperDepth = zLevels.GetDepth(_cachedUpperStairMapUid);
            _zAuxEye.CopyAlignedCroppedFrom(
                _eye,
                _cachedUpperStairMapId,
                upperDepth,
                upCrop.CropCenterWorld,
                isPrimary: false,
                drawParallax: false);
            stairAux.ClearColor = new Color(0f, 0f, 0f, 0f);
            stairAux.Eye = _zAuxEye;

            // Transmit light from Deck 0 upward through Deck +1's stairwell opening into the upward portal render.
            ZLevelRenderContext.ActiveLightSource = canTransmitFromCurrent
                ? new ZLightTransmissionSource(
                    currentMapUid,
                    _eye.Position.MapId,
                    _viewport.LightRenderTarget.Texture,
                    null,
                    currentWorldToLocal,
                    currentLightSize,
                    DepthSteps: 1,
                    IsDownwardFromAbove: false)
                : null;
            try
            {
                stairAux.Render();
            }
            finally
            {
                ZLevelRenderContext.ActiveLightSource = null;
            }

            CompositeStairPortalBatch(
                handle,
                _visibleUpwardPortals,
                stairAux.RenderTarget.Texture,
                upCrop,
                ref _zUpwardPortalShader,
                UpwardPortalColorScale);
        }
    }

    private void CompositeStairPortalBatch(
        IRenderHandle handle,
        List<StairPortalDraw> portals,
        Texture auxTexture,
        in ZCropRegion crop,
        ref ShaderInstance? shaderSlot,
        Vector3 colorScale)
    {
        if (_viewport == null || crop.CoverWidthPx <= 0 || crop.CoverHeightPx <= 0)
            return;

        var totalSlices = 0;
        for (var i = 0; i < portals.Count; i++)
        {
            totalSlices += Math.Max(0, portals[i].SampleCount - 1);
        }

        if (totalSlices <= 0)
            return;

        var requiredVerts = totalSlices * 6;
        if (_zStairPortalVertices.Length < requiredVerts)
            _zStairPortalVertices = new DrawVertexUV2DColor[requiredVerts];

        var invCoverW = 1f / crop.CoverWidthPx;
        var invCoverH = 1f / crop.CoverHeightPx;
        var vertCount = 0;

        for (var p = 0; p < portals.Count; p++)
        {
            var portal = portals[p];
            var sliceCount = portal.SampleCount - 1;
            if (sliceCount <= 0)
                continue;

            var portalColor = new Color(1f, 1f, 1f, portal.VisibilityAlpha);

            for (var s = 0; s < sliceCount; s++)
            {
                var r0 = _zStairRaySamples[portal.SampleOffset + s];
                var r1 = _zStairRaySamples[portal.SampleOffset + s + 1];

                var sNear0 = _viewport.WorldToLocal(r0.NearWorld);
                var sNear1 = _viewport.WorldToLocal(r1.NearWorld);
                var sFar0 = _viewport.WorldToLocal(r0.FarWorld);
                var sFar1 = _viewport.WorldToLocal(r1.FarWorld);

                var uv0 = new Vector2(r0.RayLength, r0.OpenAirEnd);
                var uv1 = new Vector2(r1.RayLength, r1.OpenAirEnd);

                var vNear0 = new DrawVertexUV2DColor(sNear0, uv0, portalColor)
                {
                    UV2 = new Vector2(r0.SideParam, 0f),
                };
                var vNear1 = new DrawVertexUV2DColor(sNear1, uv1, portalColor)
                {
                    UV2 = new Vector2(r1.SideParam, 0f),
                };
                var vFar1 = new DrawVertexUV2DColor(sFar1, uv1, portalColor)
                {
                    UV2 = new Vector2(r1.SideParam, 1f),
                };
                var vFar0 = new DrawVertexUV2DColor(sFar0, uv0, portalColor)
                {
                    UV2 = new Vector2(r0.SideParam, 1f),
                };

                // Choose diagonal toward the longer ray so depth discontinuities at wall corners
                // always align with the grazing shadow ray instead of protruding behind the wall.
                if (r0.RayLength <= r1.RayLength)
                {
                    _zStairPortalVertices[vertCount++] = vNear0;
                    _zStairPortalVertices[vertCount++] = vNear1;
                    _zStairPortalVertices[vertCount++] = vFar1;
                    _zStairPortalVertices[vertCount++] = vNear0;
                    _zStairPortalVertices[vertCount++] = vFar1;
                    _zStairPortalVertices[vertCount++] = vFar0;
                }
                else
                {
                    _zStairPortalVertices[vertCount++] = vNear0;
                    _zStairPortalVertices[vertCount++] = vNear1;
                    _zStairPortalVertices[vertCount++] = vFar0;
                    _zStairPortalVertices[vertCount++] = vNear1;
                    _zStairPortalVertices[vertCount++] = vFar1;
                    _zStairPortalVertices[vertCount++] = vFar0;
                }
            }
        }

        if (vertCount == 0)
            return;

        shaderSlot ??= _prototypeManager.Index<ShaderPrototype>(ZStairPortalShaderId).InstanceUnique();

        var glOriginX = (float) crop.LeftPx;
        var glOriginY = (float) (_viewport.Size.Y - (crop.TopPx + crop.CoverHeightPx));
        shaderSlot.SetParameter("portalTexOriginPx", new Vector2(glOriginX, glOriginY));
        shaderSlot.SetParameter("invPortalTexSize", new Vector2(invCoverW, invCoverH));
        shaderSlot.SetParameter("portalColorScale", colorScale);

        var activeShader = shaderSlot;
        handle.RenderInRenderTarget(_viewport.RenderTarget, () =>
        {
            var screenHandle = handle.DrawingHandleScreen;
            screenHandle.UseShader(activeShader);
            screenHandle.DrawPrimitives(
                DrawPrimitiveTopology.TriangleList,
                auxTexture,
                _zStairPortalVertices.AsSpan(0, vertCount));
            screenHandle.UseShader(null);
        }, clearColor: null);
    }

    private static bool TryComputeStairPortalsWorldBox(List<StairPortalDraw> portals, out Box2 box)
    {
        box = default;
        if (portals.Count == 0)
            return false;

        box = portals[0].WorldBounds;
        for (var i = 1; i < portals.Count; i++)
        {
            box = box.Union(portals[i].WorldBounds);
        }

        return !box.IsEmpty();
    }

    private static void AccumulatePoint(Vector2 pt, ref float minX, ref float minY, ref float maxX, ref float maxY)
    {
        if (pt.X < minX) minX = pt.X;
        if (pt.Y < minY) minY = pt.Y;
        if (pt.X > maxX) maxX = pt.X;
        if (pt.Y > maxY) maxY = pt.Y;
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
