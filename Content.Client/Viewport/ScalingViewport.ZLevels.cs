using System;
using System.Collections.Generic;
using System.Numerics;
using Content.Client.Light;
using Content.Client.Parallax;
using Content.Client._Oxyd.ZLevels.LookUp;
using Content.Client._Oxyd.ZLevels.Rendering;
using Content.Client._Oxyd.ZLevels.Systems;
using Content.Shared._Oxyd;
using Content.Shared._Oxyd.ZLevels.Components;
using Content.Shared._Oxyd.ZLevels.Systems;
using Robust.Client.Graphics;
using Robust.Client.Player;
using Robust.Shared.Graphics;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;
using Robust.Shared.Prototypes;

namespace Content.Client.Viewport;

public sealed partial class ScalingViewport
{
    private const string ZDeckCompositeShaderId = "ZDeckComposite";
    private const string ZDeckLowerCompositeShaderId = "ZDeckLowerComposite";
    private const string ZDeckCopyShaderId = "ZDeckCopy";
    private const string ZLookUpOverlayShaderId = "ZLookUpOverlayComposite";
    private const float ZCropPaddingPx = 8f;
    private const int ZAuxBucketPx = 64;
    private const int ZCopyTargetBucketPx = 128;

    private static readonly Vector3 ZLookUpOverlayTint = new(0.94f, 0.98f, 1.06f);

    private IClydeViewport? _zAuxViewport;
    private IClydeViewport? _zStairAuxViewport;
    private IClydeViewport? _zUpperAuxViewport;
    private IRenderTexture? _zDeck0CopyTarget;
    private ShaderInstance? _zDeckCompositeShader;
    private ShaderInstance? _zDeckLowerCompositeShader;
    private ShaderInstance? _zDeckCopyShader;
    private ShaderInstance? _zLookUpOverlayShader;
    private SharedMapSystem? _zMapSys;
    private SharedZLevelsSystem? _zLevelsSys;
    private ZOpeningCacheSystem? _zOpeningCacheSys;
    private SharedTransformSystem? _zTransformSys;
    private ClientZLookUpSystem? _zLookUpSys;
    private readonly OxydZEye _zAuxEye = new();
    private readonly List<(EntityUid MapUid, MapId MapId, int Depth, Box2 WorldApertureBounds)> _visibleLowerDecks = new();

    private float _zDarkenAlpha = OxydCvars.ZDarkenAlphaPerLevel.DefaultValue;
    private int _zMaxBelowRender = OxydCvars.ZMaxBelowRender.DefaultValue;
    private float _zLookUpOverlayAlpha = OxydCvars.ZLookUpOverlayAlpha.DefaultValue;

    private bool _zHasPrevLowerLight;
    private EntityUid _zPrevLowerLightMapUid = EntityUid.Invalid;
    private MapId _zPrevLowerLightMapId = MapId.Nullspace;
    private Matrix3x2 _zPrevLowerLightWorldToLocal;
    private Vector2i _zPrevLowerLightSize;

    private readonly record struct ZCropRegion(
        int LeftPx,
        int TopPx,
        int CoverWidthPx,
        int CoverHeightPx,
        int CopyLeftPx,
        int CopyTopPx,
        int CopyWidthPx,
        int CopyHeightPx,
        Vector2i AuxSize,
        Vector2 AuxRenderScale,
        Vector2 CropCenterWorld)
    {
        public UIBox2 DestRect => UIBox2.FromDimensions(new Vector2(LeftPx, TopPx), new Vector2(CoverWidthPx, CoverHeightPx));
        public UIBox2 CopyRect => UIBox2.FromDimensions(new Vector2(CopyLeftPx, CopyTopPx), new Vector2(CopyWidthPx, CopyHeightPx));
    }

    private void InitializeZLevels()
    {
        _cfg.OnValueChanged(OxydCvars.ZDarkenAlphaPerLevel, v => _zDarkenAlpha = Math.Clamp(v, 0.05f, 0.85f), true);
        _cfg.OnValueChanged(OxydCvars.ZMaxBelowRender, v => _zMaxBelowRender = Math.Clamp(v, 0, 10), true);
        _cfg.OnValueChanged(OxydCvars.ZLookUpOverlayAlpha, v => _zLookUpOverlayAlpha = Math.Clamp(v, 0.15f, 1.0f), true);
    }

    private void DisposeZLevelViewports()
    {
        _zAuxViewport?.Dispose();
        _zAuxViewport = null;

        _zStairAuxViewport?.Dispose();
        _zStairAuxViewport = null;

        _zUpperAuxViewport?.Dispose();
        _zUpperAuxViewport = null;

        _zDeck0CopyTarget?.Dispose();
        _zDeck0CopyTarget = null;

        _zDeckLowerCompositeShader?.Dispose();
        _zDeckLowerCompositeShader = null;

        _zLookUpOverlayShader?.Dispose();
        _zLookUpOverlayShader = null;

        _zMapSys = null;
        _zLevelsSys = null;
        _zOpeningCacheSys = null;
        _zTransformSys = null;
        _zLookUpSys = null;

        ResetPrevLowerLightCache();
        DisposeZStairResources();
        DisposeZLadderResources();
    }

    private void ResetPrevLowerLightCache()
    {
        _zHasPrevLowerLight = false;
        _zPrevLowerLightMapUid = EntityUid.Invalid;
        _zPrevLowerLightMapId = MapId.Nullspace;
        _zPrevLowerLightWorldToLocal = Matrix3x2.Identity;
        _zPrevLowerLightSize = Vector2i.Zero;
    }

    private IClydeViewport EnsureZAuxViewport(ref IClydeViewport? slot, Vector2i desiredSize, Vector2 renderScale, string name)
    {
        if (slot != null && slot.Size != desiredSize)
        {
            if (ReferenceEquals(slot, _zAuxViewport))
                ResetPrevLowerLightCache();

            slot.Dispose();
            slot = null;
        }

        if (slot == null)
        {
            // Aux viewports are always blitted onto _viewport.RenderTarget at exact integer scale `d`
            // (CoverWidthPx == AuxSize.X * d), so keep nearest sampling here to avoid blurring lower decks
            // or bleeding crop borders before the primary viewport's final stretch pass.
            slot = _clyde.CreateViewport(
                desiredSize,
                new TextureSampleParameters
                {
                    Filter = false,
                },
                name: name);
            slot.ClearColor = new Color(0f, 0f, 0f, 0f);
        }

        slot.RenderScale = renderScale;
        return slot;
    }

    private IRenderTexture EnsureZDeck0CopyTarget(int reqWidth, int reqHeight)
    {
        var vpSize = _viewport!.Size;
        var existingSize = _zDeck0CopyTarget?.Size ?? Vector2i.Zero;
        var baseW = existingSize.X <= vpSize.X ? existingSize.X : 0;
        var baseH = existingSize.Y <= vpSize.Y ? existingSize.Y : 0;

        var targetW = Math.Min(vpSize.X, Math.Max(baseW, RoundUpBucket(reqWidth, ZCopyTargetBucketPx)));
        var targetH = Math.Min(vpSize.Y, Math.Max(baseH, RoundUpBucket(reqHeight, ZCopyTargetBucketPx)));

        if (_zDeck0CopyTarget != null && (_zDeck0CopyTarget.Size.X != targetW || _zDeck0CopyTarget.Size.Y != targetH))
        {
            _zDeck0CopyTarget.Dispose();
            _zDeck0CopyTarget = null;
        }

        _zDeck0CopyTarget ??= _clyde.CreateRenderTarget(
            new Vector2i(targetW, targetH),
            new RenderTargetFormatParameters(RenderTargetColorFormat.Rgba8Srgb, hasDepthStencil: false),
            new TextureSampleParameters { Filter = false },
            name: "zlevels-deck0-copy");

        return _zDeck0CopyTarget;
    }

    private void RenderViewportWithZLevels(IRenderHandle handle)
    {
        if (_viewport == null)
            return;

        if (_eye == null || _eye.Position.MapId == MapId.Nullspace)
        {
            _viewport.Render();
            return;
        }

        var mapSys = _zMapSys ??= _entityManager.System<SharedMapSystem>();
        var currentMapUid = mapSys.GetMapOrInvalid(_eye.Position.MapId);
        if (!currentMapUid.IsValid() || !_entityManager.TryGetComponent<ZMapComponent>(currentMapUid, out var currentZMap))
        {
            _viewport.Render();
            return;
        }

        var openingCache = _zOpeningCacheSys ??= _entityManager.System<ZOpeningCacheSystem>();

        var prof = PerfFpsTelemetrySystem.Enabled;
        var sw = PerfFpsTelemetrySystem.SharedWatch;
        var tStart = prof ? sw.Elapsed.TotalMilliseconds : 0.0;

        // Collect LOS-culled, cascade-pruned, non-empty visible lower decks with tight world aperture bounds
        _visibleLowerDecks.Clear();
        var worldBounds = ComputeViewportWorldBox(_eye, _viewport);

        if (_zMaxBelowRender > 0 && currentZMap.MapBelow != null)
        {
            openingCache.CollectVisibleLowerDecks(
                currentMapUid,
                _eye.Position.MapId,
                _eye.Position.Position,
                worldBounds,
                _eye.DrawFov,
                _zMaxBelowRender,
                _visibleLowerDecks);
        }

        // Collect visible upward & downward stair portals once for both aperture unioning and compositing
        CollectVisibleStairPortals(currentMapUid, worldBounds);
        var tAfterCollect = prof ? sw.Elapsed.TotalMilliseconds : 0.0;
        if (prof)
        {
            PerfFpsTelemetrySystem.VpFrames++;
            PerfFpsTelemetrySystem.VpCollectMs += tAfterCollect - tStart;
            PerfFpsTelemetrySystem.VpLowerDeckSum += _visibleLowerDecks.Count;
            PerfFpsTelemetrySystem.VpStairUpSum += _visibleUpwardPortals.Count;
            PerfFpsTelemetrySystem.VpStairDnSum += _visibleDownwardPortals.Count;
        }

        // Fast-path early-out: zero lower decks visible -> vanilla single pass on _viewport with 0 extra GPU cost!
        if (_visibleLowerDecks.Count == 0)
        {
            ResetPrevLowerLightCache();
            _viewport.Eye = _eye;
            _viewport.ClearColor = Color.Black;
            ZLevelRenderContext.ActiveLightSource = null;
            var t0 = prof ? sw.Elapsed.TotalMilliseconds : 0.0;
            _viewport.Render();
            var t1 = prof ? sw.Elapsed.TotalMilliseconds : 0.0;
            RenderStairPortals(handle, currentMapUid, hasReusableDeckNeg1: false, default);
            var t2 = prof ? sw.Elapsed.TotalMilliseconds : 0.0;
            RenderLadderPreview(handle, currentMapUid, hasReusableDeckNeg1: false, default);
            var t3 = prof ? sw.Elapsed.TotalMilliseconds : 0.0;
            RenderLookUpOverlayIfActive(handle, currentMapUid);
            if (prof)
            {
                var t4 = sw.Elapsed.TotalMilliseconds;
                PerfFpsTelemetrySystem.VpDeck0Ms += t1 - t0;
                PerfFpsTelemetrySystem.VpStairMs += t2 - t1;
                PerfFpsTelemetrySystem.VpLadderMs += t3 - t2;
                PerfFpsTelemetrySystem.VpLookUpMs += t4 - t3;
                PerfFpsTelemetrySystem.VpTotalMs += t4 - tStart;
            }

            return;
        }

        // Compute the tight cropped 1x-scale region BEFORE rendering Deck 0 so _viewport.Eye is synced
        // and any off-screen/degenerate crop falls back cleanly to an opaque single pass.
        var savedEye = _eye;
        _viewport.Eye = savedEye;

        var deckNeg1Rendered = _visibleLowerDecks[0].Depth == currentZMap.Depth - 1;
        Box2 lowerApertureWorld;
        if (!deckNeg1Rendered)
        {
            lowerApertureWorld = worldBounds;
        }
        else
        {
            lowerApertureWorld = _visibleLowerDecks[0].WorldApertureBounds;
            for (var i = 1; i < _visibleLowerDecks.Count; i++)
            {
                lowerApertureWorld = lowerApertureWorld.Union(_visibleLowerDecks[i].WorldApertureBounds);
            }

            ExtendWorldBoxWithDownwardStairPortals(ref lowerApertureWorld);
        }

        var downscale = ComputeAuxDownscaleFactor();
        var existingLowerAuxSize = _zAuxViewport?.Size ?? Vector2i.Zero;
        if (!TryComputeZCropRegion(lowerApertureWorld, downscale, existingLowerAuxSize, out var lowerCrop))
        {
            ResetPrevLowerLightCache();
            _viewport.ClearColor = Color.Black;
            ZLevelRenderContext.ActiveLightSource = null;
            _viewport.Render();
            RenderStairPortals(handle, currentMapUid, hasReusableDeckNeg1: false, default);
            RenderLadderPreview(handle, currentMapUid, hasReusableDeckNeg1: false, default);
            RenderLookUpOverlayIfActive(handle, currentMapUid);
            return;
        }

        _overlayManager.TryGetOverlay<ZLightTransmissionOverlay>(out var zLightOverlay);
        _overlayManager.TryGetOverlay<BeforeLightTargetOverlay>(out var beforeLightOverlay);

        // Keep Deck 0 ALWAYS on _viewport so primary overlays (AO, LightBlur, GridStencil, WallMount, Heat/Vacuum)
        // never duplicate FBOs or thrash viewport caches onto auxiliary viewports.
        // If Deck -1 was rendered on the previous frame for this same lower map, pass its lightmap (world-space
        // reprojected, subtracting Deck -1's downward-injected light for zero feedback) so bright lower levels
        // cast an upward glow through Deck 0 openings/glass.
        ZLightTransmissionSource? upwardLightSource = null;
        if (deckNeg1Rendered &&
            _zHasPrevLowerLight &&
            _zAuxViewport != null &&
            currentZMap.MapBelow == _zPrevLowerLightMapUid &&
            _zPrevLowerLightSize.X > 0 &&
            _zPrevLowerLightSize.Y > 0 &&
            IsDeckLightingActive(_zPrevLowerLightMapUid, savedEye))
        {
            Texture? lowerSubtractTex = null;
            zLightOverlay?.TryGetTransmittedTexture(
                _zAuxViewport,
                _zPrevLowerLightMapId,
                requireUpwardOnly: false,
                out lowerSubtractTex);

            Texture? lowerAmbientTex = null;
            var lowerAmbOffset = Vector2.Zero;
            var lowerAmbScale = Vector2.One;
            beforeLightOverlay?.TryGetAmbientTexture(
                _zAuxViewport,
                _zPrevLowerLightMapId,
                _zPrevLowerLightSize,
                out lowerAmbientTex,
                out lowerAmbOffset,
                out lowerAmbScale);

            upwardLightSource = new ZLightTransmissionSource(
                _zPrevLowerLightMapUid,
                _zPrevLowerLightMapId,
                _zAuxViewport.LightRenderTarget.Texture,
                lowerSubtractTex,
                lowerAmbientTex,
                lowerAmbOffset,
                lowerAmbScale,
                _zPrevLowerLightWorldToLocal,
                _zPrevLowerLightSize,
                DepthSteps: 1,
                IsDownwardFromAbove: false);
        }

        var tDeck0Start = prof ? sw.Elapsed.TotalMilliseconds : 0.0;
        _viewport.ClearColor = new Color(0f, 0f, 0f, 0f);
        ZLevelRenderContext.SuppressParallax = true;
        ZLevelRenderContext.ActiveLightSource = upwardLightSource;
        try
        {
            _viewport.Render();
        }
        finally
        {
            ZLevelRenderContext.ActiveLightSource = null;
            ZLevelRenderContext.SuppressParallax = false;
            _viewport.ClearColor = Color.Black;
        }

        var tLowerStart = prof ? sw.Elapsed.TotalMilliseconds : 0.0;

        _zDeckCompositeShader ??= _prototypeManager.Index<ShaderPrototype>(ZDeckCompositeShaderId).Instance();
        _zDeckLowerCompositeShader ??= _prototypeManager.Index<ShaderPrototype>(ZDeckLowerCompositeShaderId).InstanceUnique();
        _zDeckCopyShader ??= _prototypeManager.Index<ShaderPrototype>(ZDeckCopyShaderId).Instance();

        var auxViewport = EnsureZAuxViewport(ref _zAuxViewport, lowerCrop.AuxSize, lowerCrop.AuxRenderScale, "zlevels-lower-aux");
        var deck0Copy = EnsureZDeck0CopyTarget(lowerCrop.CopyWidthPx, lowerCrop.CopyHeightPx);
        var copyLocalRect = UIBox2.FromDimensions(Vector2.Zero, new Vector2(lowerCrop.CopyWidthPx, lowerCrop.CopyHeightPx));
        var copyRect = lowerCrop.CopyRect;
        var destRect = lowerCrop.DestRect;
        var copyScissor = new UIBox2i(
            lowerCrop.CopyLeftPx,
            lowerCrop.CopyTopPx,
            lowerCrop.CopyLeftPx + lowerCrop.CopyWidthPx,
            lowerCrop.CopyTopPx + lowerCrop.CopyHeightPx);

        // Snapshot ONLY the cropped aperture of Deck 0 into a lightweight FBO (no depth/stencil, lossless blend_mode none)
        handle.RenderInRenderTarget(deck0Copy, () =>
        {
            var screen = handle.DrawingHandleScreen;
            screen.UseShader(_zDeckCopyShader);
            screen.DrawTextureRectRegion(_viewport.RenderTarget.Texture, copyLocalRect, subRegion: copyRect);
            screen.UseShader(null);
        }, clearColor: null);

        // Reset copyRect to opaque black + unshaded space parallax so outer space stays crisp and unshaded
        // while every lower-deck tile/entity composited on top gets depth blackening without crushing its lighting.
        var bottomIndex = _visibleLowerDecks.Count - 1;
        var bottom = _visibleLowerDecks[bottomIndex];
        handle.RenderInRenderTarget(_viewport.RenderTarget, () =>
        {
            var screen = handle.DrawingHandleScreen;
            screen.UseShader(_zDeckCopyShader);
            screen.DrawRect(copyRect, Color.Black);
            screen.UseShader(null);

            if (_overlayManager.TryGetOverlay<ParallaxOverlay>(out var parallaxOverlay) &&
                parallaxOverlay.CanDrawForMap(bottom.MapUid, bottom.MapId))
            {
                handle.SetScissor(copyScissor);
                var world = handle.DrawingHandleWorld;
                world.SetTransform(_viewport.GetWorldToLocalMatrix());
                parallaxOverlay.DrawBackground(world, bottom.MapId, savedEye.Position.Position, worldBounds);
                world.UseShader(null);
                world.SetTransform(Matrix3x2.Identity);
                handle.SetScissor(null);
            }
        }, clearColor: null);

        // Multi-pass painter's algorithm inside ONLY the cropped 1x-scale aux viewport:
        // bottom-most deck (-K) -> ... -> Deck -1. Each lower deck renders onto a transparent aux target
        // (drawParallax: false), receives downward transmitted light from Deck 0's LightRenderTarget through
        // open tiles (preserving Deck 0 shadows/flashlights while never overriding Deck -n's own lights),
        // and composites with sRGB-linearized depth darkening so perceived brightness scales as (1 - alpha)^depthBelow.
        // When deckNeg1Rendered is true, Deck -1 is rendered LAST so _zAuxViewport's color & light targets
        // remain directly reusable by downward stair portals and next-frame upward light transmission!
        var upperLightingActive = IsDeckLightingActive(currentMapUid, savedEye);
        var upperLightSize = _viewport.LightRenderTarget.Size;
        var canTransmitDownward = upperLightingActive && upperLightSize.X > 0 && upperLightSize.Y > 0;
        var upperWorldToLocal = Matrix3x2.Identity;
        Texture? upperSubtractTex = null;
        Texture? upperAmbientTex = null;
        var upperAmbOffset = Vector2.Zero;
        var upperAmbScale = Vector2.One;
        if (canTransmitDownward)
        {
            var upperLightScale = upperLightSize / (Vector2) _viewport.Size;
            upperWorldToLocal = _viewport.LightRenderTarget.GetWorldToLocalMatrix(
                savedEye,
                _viewport.RenderScale * upperLightScale);
            zLightOverlay?.TryGetTransmittedTexture(
                _viewport,
                savedEye.Position.MapId,
                requireUpwardOnly: true,
                out upperSubtractTex);
            beforeLightOverlay?.TryGetAmbientTexture(
                _viewport,
                savedEye.Position.MapId,
                upperLightSize,
                out upperAmbientTex,
                out upperAmbOffset,
                out upperAmbScale);
        }

        var lowerCompositeShader = _zDeckLowerCompositeShader;
        if (!deckNeg1Rendered)
            ResetPrevLowerLightCache();

        for (var i = bottomIndex; i >= 0; i--)
        {
            var deck = _visibleLowerDecks[i];
            var depthBelow = Math.Max(1, currentZMap.Depth - deck.Depth);

            _zAuxEye.CopyAlignedCroppedFrom(
                savedEye,
                deck.MapId,
                deck.Depth,
                lowerCrop.CropCenterWorld,
                isPrimary: false,
                drawParallax: false);

            auxViewport.ClearColor = new Color(0f, 0f, 0f, 0f);
            auxViewport.Eye = _zAuxEye;

            ZLevelRenderContext.ActiveLightSource = canTransmitDownward
                ? new ZLightTransmissionSource(
                    currentMapUid,
                    savedEye.Position.MapId,
                    _viewport.LightRenderTarget.Texture,
                    upperSubtractTex,
                    upperAmbientTex,
                    upperAmbOffset,
                    upperAmbScale,
                    upperWorldToLocal,
                    upperLightSize,
                    depthBelow,
                    IsDownwardFromAbove: true)
                : null;
            try
            {
                auxViewport.Render();
            }
            finally
            {
                ZLevelRenderContext.ActiveLightSource = null;
            }

            if (i == 0 && deckNeg1Rendered)
            {
                var auxLightSize = auxViewport.LightRenderTarget.Size;
                if (auxLightSize.X > 0 && auxLightSize.Y > 0)
                {
                    var auxLightScale = auxLightSize / (Vector2) auxViewport.Size;
                    _zPrevLowerLightMapUid = deck.MapUid;
                    _zPrevLowerLightMapId = deck.MapId;
                    _zPrevLowerLightSize = auxLightSize;
                    _zPrevLowerLightWorldToLocal = auxViewport.LightRenderTarget.GetWorldToLocalMatrix(
                        _zAuxEye,
                        auxViewport.RenderScale * auxLightScale);
                    _zHasPrevLowerLight = true;
                }
                else
                {
                    ResetPrevLowerLightCache();
                }
            }

            var darkenLinear = ComputeLinearDarkenScale(_zDarkenAlpha, depthBelow);
            lowerCompositeShader.SetParameter("darkenScale", new Vector3(darkenLinear, darkenLinear, darkenLinear));

            // On the final (topmost) lower deck pass, composite Deck 0's saved aperture back over the
            // darkened lower stack in the exact same RenderInRenderTarget pass to eliminate an extra FBO switch.
            var isFinalLowerPass = i == 0;
            handle.RenderInRenderTarget(_viewport.RenderTarget, () =>
            {
                var screen = handle.DrawingHandleScreen;
                screen.UseShader(lowerCompositeShader);
                screen.DrawTextureRect(auxViewport.RenderTarget.Texture, destRect);

                if (isFinalLowerPass)
                {
                    screen.UseShader(_zDeckCompositeShader);
                    screen.DrawTextureRectRegion(deck0Copy.Texture, copyRect, subRegion: copyLocalRect);
                }

                screen.UseShader(null);
            }, clearColor: null);
        }

        // Phase 7 hook: composite bidirectional stair portals (reuses Deck -1 in _zAuxViewport with 0 extra render pass!)
        var tStairStart = prof ? sw.Elapsed.TotalMilliseconds : 0.0;
        RenderStairPortals(handle, currentMapUid, hasReusableDeckNeg1: deckNeg1Rendered, lowerCrop);
        var tLadderStart = prof ? sw.Elapsed.TotalMilliseconds : 0.0;
        RenderLadderPreview(handle, currentMapUid, hasReusableDeckNeg1: deckNeg1Rendered, lowerCrop);
        var tLookUpStart = prof ? sw.Elapsed.TotalMilliseconds : 0.0;
        RenderLookUpOverlayIfActive(handle, currentMapUid);
        if (prof)
        {
            var tEnd = sw.Elapsed.TotalMilliseconds;
            PerfFpsTelemetrySystem.VpDeck0Ms += tLowerStart - tDeck0Start;
            PerfFpsTelemetrySystem.VpLowerAuxMs += tStairStart - tLowerStart;
            PerfFpsTelemetrySystem.VpStairMs += tLadderStart - tStairStart;
            PerfFpsTelemetrySystem.VpLadderMs += tLookUpStart - tLadderStart;
            PerfFpsTelemetrySystem.VpLookUpMs += tEnd - tLookUpStart;
            PerfFpsTelemetrySystem.VpTotalMs += tEnd - tStart;
        }
    }

    private void RenderLookUpOverlayIfActive(IRenderHandle handle, EntityUid currentMapUid)
    {
        if (_viewport == null || _eye == null || _eye.Position.MapId == MapId.Nullspace)
            return;

        var lookUpSys = _zLookUpSys ??= _entityManager.System<ClientZLookUpSystem>();
        if (!lookUpSys.TryGetLocalLookUpOverlay(out _, out var upperMapId, out var upperDepth))
            return;

        var downscale = ComputeAuxDownscaleFactor();
        var auxW = Math.Max(1, _viewport.Size.X / downscale);
        var auxH = Math.Max(1, _viewport.Size.Y / downscale);
        var auxScale = _viewport.RenderScale / downscale;
        var upperAux = EnsureZAuxViewport(ref _zUpperAuxViewport, new Vector2i(auxW, auxH), auxScale, "zlevels-lookup-upper-aux");

        _zAuxEye.CopyAlignedFrom(_eye, upperMapId, upperDepth, isPrimary: false, drawParallax: false);
        upperAux.ClearColor = new Color(0f, 0f, 0f, 0f);
        upperAux.Eye = _zAuxEye;

        ZLevelRenderContext.ActiveLightSource = null;
        upperAux.Render();

        _zLookUpOverlayShader ??= _prototypeManager.Index<ShaderPrototype>(ZLookUpOverlayShaderId).InstanceUnique();
        _zLookUpOverlayShader.SetParameter("overlayAlpha", _zLookUpOverlayAlpha);
        _zLookUpOverlayShader.SetParameter("tintColor", ZLookUpOverlayTint);

        var fullRect = UIBox2.FromDimensions(Vector2.Zero, _viewport.Size);
        var activeShader = _zLookUpOverlayShader;
        handle.RenderInRenderTarget(_viewport.RenderTarget, () =>
        {
            var screen = handle.DrawingHandleScreen;
            screen.UseShader(activeShader);
            screen.DrawTextureRect(upperAux.RenderTarget.Texture, fullRect);
            screen.UseShader(null);
        }, clearColor: null);
    }

    private bool IsDeckLightingActive(EntityUid mapUid, IEye eye)
    {
        return _lightManager.Enabled &&
               _lightManager.DrawLighting &&
               eye.DrawLight &&
               _entityManager.TryGetComponent<MapComponent>(mapUid, out var map) &&
               map.LightingEnabled;
    }

    internal static float ComputeLinearDarkenScale(float perceptualAlphaPerLevel, int depthSteps)
    {
        if (depthSteps <= 0)
            return 1f;

        var clampedAlpha = Math.Clamp(perceptualAlphaPerLevel, 0f, 0.99f);
        var perceptualScale = MathF.Pow(1f - clampedAlpha, depthSteps);
        return Color.FromSrgb(new Color(perceptualScale, perceptualScale, perceptualScale, 1f)).R;
    }

    private int ComputeAuxDownscaleFactor()
    {
        if (_viewport == null)
            return 1;

        // Render darkened lower decks & stair portals at 1x native 32px/tile pixel-art scale when the primary
        // viewport is upscaled (2x on 1080p, 3x on 1440p, 4x on 4K -> 4x-16x fewer pixels with zero art detail loss).
        var minScale = MathF.Min(_viewport.RenderScale.X, _viewport.RenderScale.Y);
        return Math.Max(1, (int) MathF.Floor(minScale));
    }

    private bool TryComputeZCropRegion(
        Box2 worldAperture,
        int downscaleFactor,
        Vector2i existingAuxSize,
        out ZCropRegion crop)
    {
        crop = default;
        if (_viewport == null || _viewport.Size.X <= 0 || _viewport.Size.Y <= 0)
            return false;

        var vpW = _viewport.Size.X;
        var vpH = _viewport.Size.Y;
        var d = Math.Max(1, downscaleFactor);

        var c0 = _viewport.WorldToLocal(worldAperture.BottomLeft);
        var c1 = _viewport.WorldToLocal(worldAperture.BottomRight);
        var c2 = _viewport.WorldToLocal(worldAperture.TopLeft);
        var c3 = _viewport.WorldToLocal(worldAperture.TopRight);

        var minX = MathF.Min(MathF.Min(c0.X, c1.X), MathF.Min(c2.X, c3.X)) - ZCropPaddingPx;
        var minY = MathF.Min(MathF.Min(c0.Y, c1.Y), MathF.Min(c2.Y, c3.Y)) - ZCropPaddingPx;
        var maxX = MathF.Max(MathF.Max(c0.X, c1.X), MathF.Max(c2.X, c3.X)) + ZCropPaddingPx;
        var maxY = MathF.Max(MathF.Max(c0.Y, c1.Y), MathF.Max(c2.Y, c3.Y)) + ZCropPaddingPx;

        var clampedMinX = MathF.Max(0f, minX);
        var clampedMinY = MathF.Max(0f, minY);
        var clampedMaxX = MathF.Min(vpW, maxX);
        var clampedMaxY = MathF.Min(vpH, maxY);
        if (clampedMaxX <= clampedMinX || clampedMaxY <= clampedMinY)
            return false;

        var phaseX = 0;
        var phaseY = 0;
        if (d > 1)
            ComputeGridSnapPhase(d, out phaseX, out phaseY);

        var maxAuxW = Math.Max(1, (vpW + d - 1) / d + (d > 1 ? 1 : 0));
        var maxAuxH = Math.Max(1, (vpH + d - 1) / d + (d > 1 ? 1 : 0));

        var minLeftForSpan = AlignDownToPhase((int) MathF.Floor(clampedMinX), d, phaseX);
        var minTopForSpan = AlignDownToPhase((int) MathF.Floor(clampedMinY), d, phaseY);
        var maxRightPx = (int) MathF.Ceiling(clampedMaxX);
        var maxBottomPx = (int) MathF.Ceiling(clampedMaxY);

        var reqAuxW = Math.Clamp((maxRightPx - minLeftForSpan + d - 1) / d, 1, maxAuxW);
        var reqAuxH = Math.Clamp((maxBottomPx - minTopForSpan + d - 1) / d, 1, maxAuxH);

        // High-water-mark 64px bucketing avoids FBO reallocation churn while moving
        var baseW = existingAuxSize.X <= maxAuxW ? existingAuxSize.X : 0;
        var baseH = existingAuxSize.Y <= maxAuxH ? existingAuxSize.Y : 0;
        var bucketW = Math.Min(maxAuxW, Math.Max(baseW, RoundUpBucket(reqAuxW, ZAuxBucketPx)));
        var bucketH = Math.Min(maxAuxH, Math.Max(baseH, RoundUpBucket(reqAuxH, ZAuxBucketPx)));

        var coverW = bucketW * d;
        var coverH = bucketH * d;

        var centerX = (clampedMinX + clampedMaxX) * 0.5f;
        var centerY = (clampedMinY + clampedMaxY) * 0.5f;

        var leftPx = ComputeAlignedCropOrigin(centerX, coverW, vpW, minLeftForSpan, maxRightPx, d, phaseX);
        var topPx = ComputeAlignedCropOrigin(centerY, coverH, vpH, minTopForSpan, maxBottomPx, d, phaseY);

        var copyLeft = Math.Max(0, leftPx);
        var copyTop = Math.Max(0, topPx);
        var copyRight = Math.Min(vpW, leftPx + coverW);
        var copyBottom = Math.Min(vpH, topPx + coverH);
        var copyW = copyRight - copyLeft;
        var copyH = copyBottom - copyTop;
        if (copyW <= 0 || copyH <= 0)
            return false;

        var destCenterPx = new Vector2(leftPx + coverW * 0.5f, topPx + coverH * 0.5f);
        var cropCenterWorld = _viewport.LocalToWorld(destCenterPx).Position;
        var auxRenderScale = _viewport.RenderScale / d;

        crop = new ZCropRegion(
            leftPx,
            topPx,
            coverW,
            coverH,
            copyLeft,
            copyTop,
            copyW,
            copyH,
            new Vector2i(bucketW, bucketH),
            auxRenderScale,
            cropCenterWorld);
        return true;
    }

    private void ComputeGridSnapPhase(int downscaleFactor, out int phaseX, out int phaseY)
    {
        phaseX = 0;
        phaseY = 0;

        if (_viewport == null || _eye == null || downscaleFactor <= 1)
            return;

        var refWorldPos = Vector2.Zero;
        var mapSys = _zMapSys ??= _entityManager.System<SharedMapSystem>();
        if (mapSys.TryFindGridAt(_eye.Position.MapId, _eye.Position.Position, out var gridUid, out _))
        {
            var xformSys = _zTransformSys ??= _entityManager.System<SharedTransformSystem>();
            refWorldPos = xformSys.GetWorldPosition(gridUid);
        }

        // Match Clyde's GetPixelSnapOffset rounding so 1x aux viewports snap to the exact same
        // Deck 0 pixel phase instead of jumping in d-pixel steps relative to Deck 0 while moving.
        var refLocal = _viewport.WorldToLocal(refWorldPos);
        if (!float.IsFinite(refLocal.X) || !float.IsFinite(refLocal.Y) ||
            MathF.Abs(refLocal.X) > 1e8f || MathF.Abs(refLocal.Y) > 1e8f)
        {
            return;
        }

        phaseX = PositiveMod((int) MathF.Round(refLocal.X), downscaleFactor);
        phaseY = PositiveMod((int) MathF.Round(refLocal.Y), downscaleFactor);
    }

    internal static int ComputeAlignedCropOrigin(
        float center,
        int cover,
        int vpExtent,
        int maxAllowedOrigin,
        int maxCoveredEdge,
        int d,
        int phase)
    {
        var minAllowedOrigin = AlignUpToPhase(maxCoveredEdge - cover, d, phase);
        if (minAllowedOrigin > maxAllowedOrigin)
            minAllowedOrigin = maxAllowedOrigin;

        var maxWithinVp = Math.Max(0, vpExtent - cover);
        var centered = Math.Clamp((int) MathF.Floor(center - cover * 0.5f), 0, maxWithinVp);
        var aligned = AlignDownToPhase(centered, d, phase);
        if (aligned < 0 && aligned + d <= maxAllowedOrigin)
            aligned += d;

        return Math.Clamp(aligned, minAllowedOrigin, maxAllowedOrigin);
    }

    internal static int PositiveMod(int value, int modulus)
    {
        var rem = value % modulus;
        return rem < 0 ? rem + modulus : rem;
    }

    internal static int AlignDownToPhase(int value, int d, int phase)
    {
        if (d <= 1)
            return value;

        return value - PositiveMod(value - phase, d);
    }

    internal static int AlignUpToPhase(int value, int d, int phase)
    {
        if (d <= 1)
            return value;

        var rem = PositiveMod(value - phase, d);
        return rem == 0 ? value : value + (d - rem);
    }

    private static int RoundUpBucket(int value, int bucket)
    {
        return Math.Max(bucket, ((value + bucket - 1) / bucket) * bucket);
    }

    partial void CollectVisibleStairPortals(EntityUid currentMapUid, Box2 worldBounds);

    partial void ExtendWorldBoxWithDownwardStairPortals(ref Box2 worldBox);

    /// <summary>
    /// Hook implemented in Phase 7 for visually continuous bidirectional stair portal insets.
    /// </summary>
    partial void RenderStairPortals(IRenderHandle handle, EntityUid currentMapUid, bool hasReusableDeckNeg1, ZCropRegion reusableDeckNeg1Crop);

    partial void RenderLadderPreview(IRenderHandle handle, EntityUid currentMapUid, bool hasReusableDeckNeg1, ZCropRegion reusableDeckNeg1Crop);

    partial void DisposeZStairResources();

    partial void DisposeZLadderResources();

    private static Box2 ComputeViewportWorldBox(IEye eye, IClydeViewport viewport)
    {
        var halfSizeMeters = ((Vector2) viewport.Size / (viewport.RenderScale * EyeManager.PixelsPerMeter)) * eye.Zoom * 0.5f;
        var center = eye.Position.Position + eye.Offset;
        var rot = eye.Rotation;
        var absCos = MathF.Abs(MathF.Cos((float) rot.Theta));
        var absSin = MathF.Abs(MathF.Sin((float) rot.Theta));
        var extX = halfSizeMeters.X * absCos + halfSizeMeters.Y * absSin + 1f;
        var extY = halfSizeMeters.X * absSin + halfSizeMeters.Y * absCos + 1f;
        return new Box2(center.X - extX, center.Y - extY, center.X + extX, center.Y + extY);
    }
}
