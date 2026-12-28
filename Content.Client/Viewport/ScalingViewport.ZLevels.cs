using System;
using System.Collections.Generic;
using System.Numerics;
using Content.Client.Light;
using Content.Client.Parallax;
using Content.Client._Oxyd.ZLevels.LookUp;
using Content.Client._Oxyd.ZLevels.Rendering;
using Content.Client._Oxyd.ZLevels.Systems;
using Content.Shared._Oxyd;
using Content.Shared._Oxyd.Visibility;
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
    private const float ZCropPaddingPx = 16f;
    private const float ZCropOverscanTiles = 1.5f;
    private const int ZCropMaxOverscanAuxPx = 96;
    private const int ZAuxBucketPx = 64;
    private const int ZCopyTargetBucketPx = 128;
    private const double ZCropShrinkHysteresisSeconds = 1.5;

    private enum ZStairAuxCacheKind : byte
    {
        None = 0,
        UpwardStair = 1,
        DownwardStair = 2,
        Ladder = 3,
    }

    private static readonly Vector3 ZLookUpOverlayTint = new(0.94f, 0.98f, 1.06f);

    private readonly Robust.Shared.Timing.Stopwatch _zAuxThrottleWatch = new();
    private IClydeViewport? _zAuxViewport;
    private IClydeViewport? _zStairAuxViewport;
    private IClydeViewport? _zUpperAuxViewport;
    private IRenderTexture? _zDeck0CopyTarget;
    private IRenderTexture? _zLowerStackCache;
    private ShaderInstance? _zDeckCompositeShader;
    private ShaderInstance? _zDeckLowerCompositeShader;
    private ShaderInstance? _zDeckCopyShader;
    private ShaderInstance? _zLookUpOverlayShader;
    private SharedMapSystem? _zMapSys;
    private SharedZLevelsSystem? _zLevelsSys;
    private ZOpeningCacheSystem? _zOpeningCacheSys;
    private TileVisibilitySystem? _zTileVisibilitySys;
    private SharedTransformSystem? _zTransformSys;
    private ClientZLookUpSystem? _zLookUpSys;
    private readonly OxydZEye _zAuxEye = new();
    private readonly OxydZEye _zPrimaryLookUpEye = new();
    private readonly List<(EntityUid MapUid, MapId MapId, int Depth, Box2 WorldApertureBounds)> _visibleLowerDecks = new();

    private float _zDarkenAlpha = OxydCvars.ZDarkenAlphaPerLevel.DefaultValue;
    private int _zMaxBelowRender = OxydCvars.ZMaxBelowRender.DefaultValue;
    private float _zLookUpOverlayAlpha = OxydCvars.ZLookUpOverlayAlpha.DefaultValue;
    private double _zAuxMinRenderIntervalSeconds = 1.0 / OxydCvars.ZAuxMaxFps.DefaultValue;

    private bool _zHasPrevLowerLight;
    private EntityUid _zPrevLowerLightMapUid = EntityUid.Invalid;
    private MapId _zPrevLowerLightMapId = MapId.Nullspace;
    private Matrix3x2 _zPrevLowerLightWorldToLocal;
    private Vector2i _zPrevLowerLightSize;

    // 60 Hz lower-deck render cache (world-space reprojected on intermediate 120+ FPS frames)
    private bool _zLowerCacheValid;
    private bool _zLowerCacheUsesStackTarget;
    private double _zLowerCacheTime;
    private EntityUid _zLowerCacheCurrentMapUid = EntityUid.Invalid;
    private int _zLowerCacheDeckCount;
    private int _zLowerCacheDeckHash;
    private int _zLowerCacheOpeningsVersion;
    private Angle _zLowerCacheEyeRot;
    private Vector2 _zLowerCacheEyeZoom;
    private Vector2i _zLowerCacheVpSize;
    private Vector2 _zLowerCacheVpScale;
    private float _zLowerCacheDarkenAlpha;
    private int _zLowerCacheSingleDepthBelow;
    private Vector2 _zLowerCacheCenterWorld;
    private int _zLowerCacheCoverW;
    private int _zLowerCacheCoverH;
    private Vector2i _zLowerCacheAuxSize;
    private Vector2 _zLowerCacheAuxRenderScale;
    private bool _zLowerCacheDeckNeg1Rendered;

    // 60 Hz shared stair/ladder aux viewport render cache
    private ZStairAuxCacheKind _zStairAuxCacheKind;
    private double _zStairAuxCacheTime;
    private MapId _zStairAuxCacheMapId = MapId.Nullspace;
    private Angle _zStairAuxCacheEyeRot;
    private Vector2 _zStairAuxCacheEyeZoom;
    private Vector2i _zStairAuxCacheVpSize;
    private Vector2 _zStairAuxCacheVpScale;
    private Vector2 _zStairAuxCacheCenterWorld;
    private int _zStairAuxCacheCoverW;
    private int _zStairAuxCacheCoverH;
    private Vector2i _zStairAuxCacheAuxSize;
    private Vector2 _zStairAuxCacheAuxRenderScale;

    // World-space reprojected look-up overlay aux viewport cache
    private bool _zLookUpCacheValid;
    private double _zLookUpCacheTime;
    private MapId _zLookUpCacheMapId = MapId.Nullspace;
    private Angle _zLookUpCacheEyeRot;
    private Vector2 _zLookUpCacheEyeZoom;
    private Vector2i _zLookUpCacheVpSize;
    private Vector2 _zLookUpCacheVpScale;
    private Vector2 _zLookUpCacheCenterWorld;
    private int _zLookUpCacheCoverW;
    private int _zLookUpCacheCoverH;
    private Vector2i _zLookUpCacheAuxSize;
    private Vector2 _zLookUpCacheAuxRenderScale;

    // Cached 3D view-angle Look-Up visibility tiles & batched quad buffers
    private EntityUid _zLookUpVisLowerGrid;
    private EntityUid _zLookUpVisUpperGrid;
    private Vector2i _zLookUpVisQuantizedEye;
    private Box2i _zLookUpVisTileBounds;
    private int _zLookUpVisLowerRev = -1;
    private int _zLookUpVisUpperRev = -1;
    private readonly List<Vector2i> _zLookUpVisibleTiles = new(256);
    private readonly List<Vector2i> _zLookUpOccludedTiles = new(512);
    private readonly List<Box2> _zLookUpVisibleRuns = new(128);
    private readonly List<Box2> _zLookUpOccludedRuns = new(256);
    private DrawVertexUV2DColor[] _zLookUpVisVerts = Array.Empty<DrawVertexUV2DColor>();
    private DrawVertexUV2DColor[] _zLookUpOccVerts = Array.Empty<DrawVertexUV2DColor>();

    // Crop shrink hysteresis timers (prevents permanent high-water-mark full-screen lock)
    private double _zLowerShrinkStartTime = -1.0;
    private double _zStairShrinkStartTime = -1.0;
    private double _zLookUpShrinkStartTime = -1.0;
    private double _zCopyShrinkStartTime = -1.0;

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
        _zAuxThrottleWatch.Start();
        _cfg.OnValueChanged(OxydCvars.ZDarkenAlphaPerLevel, v => _zDarkenAlpha = Math.Clamp(v, 0.05f, 0.85f), true);
        _cfg.OnValueChanged(OxydCvars.ZMaxBelowRender, v => _zMaxBelowRender = Math.Clamp(v, 0, 10), true);
        _cfg.OnValueChanged(OxydCvars.ZLookUpOverlayAlpha, v => _zLookUpOverlayAlpha = Math.Clamp(v, 0.15f, 1.0f), true);
        _cfg.OnValueChanged(OxydCvars.ZAuxMaxFps, v => _zAuxMinRenderIntervalSeconds = 1.0 / Math.Clamp(v, 10f, 240f), true);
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

        _zLowerStackCache?.Dispose();
        _zLowerStackCache = null;

        _zDeckLowerCompositeShader?.Dispose();
        _zDeckLowerCompositeShader = null;

        _zLookUpOverlayShader?.Dispose();
        _zLookUpOverlayShader = null;

        _zMapSys = null;
        _zLevelsSys = null;
        _zOpeningCacheSys = null;
        _zTileVisibilitySys = null;
        _zTransformSys = null;
        _zLookUpSys = null;

        _zLowerCacheValid = false;
        _zStairAuxCacheKind = ZStairAuxCacheKind.None;
        _zLookUpCacheValid = false;
        _zLookUpVisLowerRev = -1;
        _zLookUpVisUpperRev = -1;
        _zLookUpVisibleTiles.Clear();
        _zLookUpOccludedTiles.Clear();
        _zLookUpVisibleRuns.Clear();
        _zLookUpOccludedRuns.Clear();
        _zLowerShrinkStartTime = -1.0;
        _zStairShrinkStartTime = -1.0;
        _zLookUpShrinkStartTime = -1.0;
        _zCopyShrinkStartTime = -1.0;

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
            {
                ResetPrevLowerLightCache();
                _zLowerCacheValid = false;
            }
            else if (ReferenceEquals(slot, _zStairAuxViewport))
            {
                _zStairAuxCacheKind = ZStairAuxCacheKind.None;
            }
            else if (ReferenceEquals(slot, _zUpperAuxViewport))
            {
                _zLookUpCacheValid = false;
            }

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

        var reqBucketW = Math.Min(vpSize.X, RoundUpBucket(reqWidth, ZCopyTargetBucketPx));
        var reqBucketH = Math.Min(vpSize.Y, RoundUpBucket(reqHeight, ZCopyTargetBucketPx));

        var now = _zAuxThrottleWatch.Elapsed.TotalSeconds;
        int targetW;
        int targetH;
        if (baseW > 0 && baseH > 0 && (reqBucketW < baseW || reqBucketH < baseH))
        {
            if (_zCopyShrinkStartTime < 0.0)
                _zCopyShrinkStartTime = now;

            if (now - _zCopyShrinkStartTime >= ZCropShrinkHysteresisSeconds)
            {
                targetW = reqBucketW;
                targetH = reqBucketH;
                _zCopyShrinkStartTime = -1.0;
            }
            else
            {
                targetW = Math.Min(vpSize.X, Math.Max(baseW, reqBucketW));
                targetH = Math.Min(vpSize.Y, Math.Max(baseH, reqBucketH));
            }
        }
        else
        {
            _zCopyShrinkStartTime = -1.0;
            targetW = Math.Min(vpSize.X, Math.Max(baseW, reqBucketW));
            targetH = Math.Min(vpSize.Y, Math.Max(baseH, reqBucketH));
        }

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

    private IRenderTexture EnsureZLowerStackCache(Vector2i auxSize)
    {
        if (_zLowerStackCache != null && _zLowerStackCache.Size != auxSize)
        {
            _zLowerStackCache.Dispose();
            _zLowerStackCache = null;
            _zLowerCacheValid = false;
        }

        _zLowerStackCache ??= _clyde.CreateRenderTarget(
            auxSize,
            new RenderTargetFormatParameters(RenderTargetColorFormat.Rgba8Srgb, hasDepthStencil: false),
            new TextureSampleParameters { Filter = false },
            name: "zlevels-lower-stack-cache");

        return _zLowerStackCache;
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

        // Check whether normal-player EyeAbove Look-Up occlusion is active on this primary viewport.
        // When active, render Deck +1 with Clyde's center-based DrawFov suppressed so Deck +1 walls directly
        // above the player's head don't falsely hide nearby open skylights; ZLookUpOcclusionOverlay authoritatively
        // blacks out every roof-blocked, wall-blocked, and view-angle-occluded tile instead.
        var lookUpSys = _zLookUpSys ??= _entityManager.System<ClientZLookUpSystem>();
        var useLookUpEyeAboveOcclusion = lookUpSys.ShouldApplyLookUpOcclusion(_eye) &&
                                         lookUpSys.TryGetLocalLookUpEyeAbove(out _, out _, out _, out var lookUpEyeAboveMapId, out _) &&
                                         lookUpEyeAboveMapId == _eye.Position.MapId;
        var primaryEyeForDeck0 = _eye;
        if (useLookUpEyeAboveOcclusion)
        {
            _zPrimaryLookUpEye.CopyAlignedFrom(_eye, _eye.Position.MapId, currentZMap.Depth, isPrimary: true, drawParallax: true, drawFovOverride: false);
            primaryEyeForDeck0 = _zPrimaryLookUpEye;
        }

        // Fast-path early-out: zero lower decks visible -> vanilla single pass on _viewport with 0 extra GPU cost!
        if (_visibleLowerDecks.Count == 0)
        {
            _zLowerCacheValid = false;
            ResetPrevLowerLightCache();
            _viewport.Eye = primaryEyeForDeck0;
            _viewport.ClearColor = Color.Black;
            ZLevelRenderContext.ActiveLightSource = null;
            ZLevelRenderContext.LookUpEyeAboveOccluded = useLookUpEyeAboveOcclusion;
            var t0 = prof ? sw.Elapsed.TotalMilliseconds : 0.0;
            try
            {
                _viewport.Render();
            }
            finally
            {
                ZLevelRenderContext.LookUpEyeAboveOccluded = false;
                _viewport.Eye = _eye;
            }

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

        var nowSec = _zAuxThrottleWatch.Elapsed.TotalSeconds;
        var deckHash = ComputeVisibleLowerDecksHash();
        var openingsVersion = openingCache.VisibleDeck0OpeningsVersion;
        var canReuseLowerCache = TryReuseCachedLowerStack(
            nowSec,
            currentMapUid,
            lowerApertureWorld,
            deckHash,
            openingsVersion,
            out var lowerCrop);

        if (!canReuseLowerCache)
        {
            var downscale = ComputeAuxDownscaleFactor();
            var existingLowerAuxSize = _zAuxViewport?.Size ?? Vector2i.Zero;
            if (!TryComputeZCropRegion(lowerApertureWorld, downscale, existingLowerAuxSize, ref _zLowerShrinkStartTime, out lowerCrop))
            {
                _zLowerCacheValid = false;
                ResetPrevLowerLightCache();
                _viewport.ClearColor = Color.Black;
                ZLevelRenderContext.ActiveLightSource = null;
                _viewport.Render();
                RenderStairPortals(handle, currentMapUid, hasReusableDeckNeg1: false, default);
                RenderLadderPreview(handle, currentMapUid, hasReusableDeckNeg1: false, default);
                RenderLookUpOverlayIfActive(handle, currentMapUid);
                return;
            }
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

        var bottomIndex = _visibleLowerDecks.Count - 1;
        var bottom = _visibleLowerDecks[bottomIndex];
        var copyScissor = new UIBox2i(
            lowerCrop.CopyLeftPx,
            lowerCrop.CopyTopPx,
            lowerCrop.CopyLeftPx + lowerCrop.CopyWidthPx,
            lowerCrop.CopyTopPx + lowerCrop.CopyHeightPx);
        var cropCoversFullViewport = copyScissor.Left <= 0 &&
                                     copyScissor.Top <= 0 &&
                                     copyScissor.Right >= _viewport.Size.X &&
                                     copyScissor.Bottom >= _viewport.Size.Y;

        var tDeck0Start = prof ? sw.Elapsed.TotalMilliseconds : 0.0;
        _viewport.ClearColor = new Color(0f, 0f, 0f, 0f);
        if (cropCoversFullViewport)
        {
            ZLevelRenderContext.SuppressParallax = true;
            ZLevelRenderContext.ParallaxHoleRect = null;
        }
        else
        {
            // Keep copyScissor transparent (alpha=0) so Deck 0's snapshot exposes lower decks underneath,
            // while still drawing seamless space parallax everywhere outside copyScissor so space tiles
            // outside the cropped lower-deck aperture never turn black as the crop shifts or shrinks.
            ZLevelRenderContext.SuppressParallax = false;
            ZLevelRenderContext.ParallaxHoleRect = copyScissor;
            ZLevelRenderContext.ParallaxOverrideMapUid = bottom.MapUid;
            ZLevelRenderContext.ParallaxOverrideMapId = bottom.MapId;
        }

        ZLevelRenderContext.ActiveLightSource = upwardLightSource;
        ZLevelRenderContext.LookUpEyeAboveOccluded = useLookUpEyeAboveOcclusion;
        _viewport.Eye = primaryEyeForDeck0;
        try
        {
            _viewport.Render();
        }
        finally
        {
            ZLevelRenderContext.ActiveLightSource = null;
            ZLevelRenderContext.LookUpEyeAboveOccluded = false;
            ZLevelRenderContext.SuppressParallax = false;
            ZLevelRenderContext.ParallaxHoleRect = null;
            ZLevelRenderContext.ParallaxOverrideMapUid = EntityUid.Invalid;
            ZLevelRenderContext.ParallaxOverrideMapId = MapId.Nullspace;
            _viewport.Eye = savedEye;
            _viewport.ClearColor = Color.Black;
        }

        var tLowerStart = prof ? sw.Elapsed.TotalMilliseconds : 0.0;

        _zDeckCompositeShader ??= _prototypeManager.Index<ShaderPrototype>(ZDeckCompositeShaderId).Instance();
        _zDeckLowerCompositeShader ??= _prototypeManager.Index<ShaderPrototype>(ZDeckLowerCompositeShaderId).InstanceUnique();
        _zDeckCopyShader ??= _prototypeManager.Index<ShaderPrototype>(ZDeckCopyShaderId).Instance();

        var deck0Copy = EnsureZDeck0CopyTarget(lowerCrop.CopyWidthPx, lowerCrop.CopyHeightPx);
        var copyLocalRect = UIBox2.FromDimensions(Vector2.Zero, new Vector2(lowerCrop.CopyWidthPx, lowerCrop.CopyHeightPx));
        var copyRect = lowerCrop.CopyRect;
        var destRect = lowerCrop.DestRect;

        // Snapshot ONLY the cropped aperture of Deck 0 into a lightweight FBO (no depth/stencil, lossless blend_mode none)
        handle.RenderInRenderTarget(deck0Copy, () =>
        {
            var screen = handle.DrawingHandleScreen;
            screen.SetTransform(Matrix3x2.Identity);
            screen.UseShader(_zDeckCopyShader);
            screen.DrawTextureRectRegion(_viewport.RenderTarget.Texture, copyLocalRect, subRegion: copyRect);
            screen.UseShader(null);
        }, clearColor: null);

        // Reset copyRect to opaque black + unshaded space parallax so outer space stays crisp and unshaded
        // while every lower-deck tile/entity composited on top gets depth blackening without crushing its lighting.
        handle.RenderInRenderTarget(_viewport.RenderTarget, () =>
        {
            var screen = handle.DrawingHandleScreen;
            screen.SetTransform(Matrix3x2.Identity);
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

        var lowerCompositeShader = _zDeckLowerCompositeShader;
        if (canReuseLowerCache)
        {
            if (prof)
                PerfFpsTelemetrySystem.VpLowerHit++;

            // Cached lower-deck hit: composite the world-space reprojected lower-deck texture + saved Deck 0 aperture
            // in a single pass with zero auxiliary viewport renders.
            var useStackTex = _zLowerCacheUsesStackTarget;
            var cachedLowerTex = useStackTex
                ? _zLowerStackCache!.Texture
                : _zAuxViewport!.RenderTarget.Texture;
            if (!useStackTex)
            {
                var darkenLinear = ComputeLinearDarkenScale(_zDarkenAlpha, _zLowerCacheSingleDepthBelow);
                lowerCompositeShader.SetParameter("darkenScale", new Vector3(darkenLinear, darkenLinear, darkenLinear));
            }

            handle.RenderInRenderTarget(_viewport.RenderTarget, () =>
            {
                handle.SetScissor(copyScissor);
                var screen = handle.DrawingHandleScreen;
                screen.SetTransform(Matrix3x2.Identity);
                screen.UseShader(useStackTex ? _zDeckCompositeShader : lowerCompositeShader);
                screen.DrawTextureRect(cachedLowerTex, destRect);
                handle.SetScissor(null);

                screen.UseShader(_zDeckCompositeShader);
                screen.DrawTextureRectRegion(deck0Copy.Texture, copyRect, subRegion: copyLocalRect);
                screen.UseShader(null);
            }, clearColor: null);
        }
        else
        {
            if (prof)
                PerfFpsTelemetrySystem.VpLowerMiss++;

            var auxViewport = EnsureZAuxViewport(ref _zAuxViewport, lowerCrop.AuxSize, lowerCrop.AuxRenderScale, "zlevels-lower-aux");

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

            if (!deckNeg1Rendered)
                ResetPrevLowerLightCache();

            var multiDeckStack = _visibleLowerDecks.Count > 1;
            var stackTarget = multiDeckStack ? EnsureZLowerStackCache(lowerCrop.AuxSize) : null;
            var stackLocalRect = multiDeckStack
                ? UIBox2.FromDimensions(Vector2.Zero, lowerCrop.AuxSize)
                : default;
            var singleDepthBelow = 1;

            for (var i = bottomIndex; i >= 0; i--)
            {
                var deck = _visibleLowerDecks[i];
                var depthBelow = Math.Max(1, currentZMap.Depth - deck.Depth);
                if (i == 0)
                    singleDepthBelow = depthBelow;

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

                var isFinalLowerPass = i == 0;
                if (multiDeckStack)
                {
                    // Accumulate darkened lower decks into the cached stack FBO (premultiplied-alpha mix),
                    // then blit the full stack + Deck 0 aperture onto _viewport in a single pass.
                    // Clear to transparent black (0,0,0,0), NOT Color.Transparent (1,1,1,0), so premultiplied-alpha
                    // accumulation never blends white into semi-transparent pixels before ZDeckComposite un-premultiplies.
                    handle.RenderInRenderTarget(stackTarget!, () =>
                    {
                        var screen = handle.DrawingHandleScreen;
                        screen.SetTransform(Matrix3x2.Identity);
                        screen.UseShader(lowerCompositeShader);
                        screen.DrawTextureRect(auxViewport.RenderTarget.Texture, stackLocalRect);
                        screen.UseShader(null);
                    }, clearColor: i == bottomIndex ? new Color(0f, 0f, 0f, 0f) : null);

                    if (isFinalLowerPass)
                    {
                        handle.RenderInRenderTarget(_viewport.RenderTarget, () =>
                        {
                            handle.SetScissor(copyScissor);
                            var screen = handle.DrawingHandleScreen;
                            screen.SetTransform(Matrix3x2.Identity);
                            screen.UseShader(_zDeckCompositeShader);
                            screen.DrawTextureRect(stackTarget!.Texture, destRect);
                            handle.SetScissor(null);

                            screen.DrawTextureRectRegion(deck0Copy.Texture, copyRect, subRegion: copyLocalRect);
                            screen.UseShader(null);
                        }, clearColor: null);
                    }
                }
                else
                {
                    // Single lower deck: composite directly onto _viewport with Deck 0 in one pass (no extra FBO).
                    handle.RenderInRenderTarget(_viewport.RenderTarget, () =>
                    {
                        handle.SetScissor(copyScissor);
                        var screen = handle.DrawingHandleScreen;
                        screen.SetTransform(Matrix3x2.Identity);
                        screen.UseShader(lowerCompositeShader);
                        screen.DrawTextureRect(auxViewport.RenderTarget.Texture, destRect);
                        handle.SetScissor(null);

                        if (isFinalLowerPass)
                        {
                            screen.UseShader(_zDeckCompositeShader);
                            screen.DrawTextureRectRegion(deck0Copy.Texture, copyRect, subRegion: copyLocalRect);
                        }

                        screen.UseShader(null);
                    }, clearColor: null);
                }
            }

            // Record 60 Hz cache metadata for intermediate frames
            _zLowerCacheValid = true;
            _zLowerCacheUsesStackTarget = multiDeckStack;
            _zLowerCacheTime = nowSec;
            _zLowerCacheCurrentMapUid = currentMapUid;
            _zLowerCacheDeckCount = _visibleLowerDecks.Count;
            _zLowerCacheDeckHash = deckHash;
            _zLowerCacheOpeningsVersion = openingsVersion;
            _zLowerCacheEyeRot = savedEye.Rotation;
            _zLowerCacheEyeZoom = savedEye.Zoom;
            _zLowerCacheVpSize = _viewport.Size;
            _zLowerCacheVpScale = _viewport.RenderScale;
            _zLowerCacheDarkenAlpha = _zDarkenAlpha;
            _zLowerCacheSingleDepthBelow = singleDepthBelow;
            _zLowerCacheCenterWorld = lowerCrop.CropCenterWorld;
            _zLowerCacheCoverW = lowerCrop.CoverWidthPx;
            _zLowerCacheCoverH = lowerCrop.CoverHeightPx;
            _zLowerCacheAuxSize = lowerCrop.AuxSize;
            _zLowerCacheAuxRenderScale = lowerCrop.AuxRenderScale;
            _zLowerCacheDeckNeg1Rendered = deckNeg1Rendered;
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

        var applyOcclusion = lookUpSys.ShouldApplyLookUpOcclusion(_eye);
        if (!applyOcclusion)
        {
            RenderUnoccludedLookUpOverlay(handle, upperMapId, upperDepth);
            return;
        }

        // Normal player Look-Up Overlay mode: enforce physical roof blockage, Deck 0 / Deck +1 walls,
        // and 3D view-angle geometry so roof tiles above the player are fully blacked while nearby open tiles
        // and obtuse-angle upper-deck tiles are cleanly revealed.
        var mapSys = _zMapSys ??= _entityManager.System<SharedMapSystem>();
        var xformSys = _zTransformSys ??= _entityManager.System<SharedTransformSystem>();
        var zLevelsSys = _zLevelsSys ??= _entityManager.System<SharedZLevelsSystem>();
        var openingCache = _zOpeningCacheSys ??= _entityManager.System<ZOpeningCacheSystem>();
        var tileVis = _zTileVisibilitySys ??= _entityManager.System<TileVisibilitySystem>();

        var eyeWorldPos = _eye.Position.Position;
        if (_playerManager.LocalEntity is { Valid: true } localEnt &&
            _entityManager.TryGetComponent<TransformComponent>(localEnt, out var localXform) &&
            localXform.MapID == _eye.Position.MapId)
        {
            eyeWorldPos = xformSys.GetWorldPosition(localXform);
        }

        MapGridComponent? lowerGrid = null;
        ZOpeningCacheComponent? lowerCache = null;
        if (mapSys.TryFindGridAt(_eye.Position.MapId, eyeWorldPos, out var lowerGridUid, out lowerGrid) && lowerGrid.TileSize > 0f)
            lowerCache = openingCache.EnsureCache(lowerGridUid, lowerGrid);

        EntityUid upperGridUid = EntityUid.Invalid;
        MapGridComponent? upperGrid = null;
        ZOpeningCacheComponent? upperCache = null;

        if (lowerGridUid.IsValid() &&
            zLevelsSys.TryGetDeckGridOffset(lowerGridUid, +1, out var sibUpperUid) &&
            _entityManager.TryGetComponent(sibUpperUid, out upperGrid) &&
            upperGrid.TileSize > 0f)
        {
            upperGridUid = sibUpperUid;
            upperCache = openingCache.EnsureCache(upperGridUid, upperGrid);
        }
        else if (mapSys.TryFindGridAt(upperMapId, eyeWorldPos, out var foundUpperUid, out upperGrid) && upperGrid.TileSize > 0f)
        {
            upperGridUid = foundUpperUid;
            upperCache = openingCache.EnsureCache(upperGridUid, upperGrid);
        }

        var refGridUid = upperGrid != null ? upperGridUid : lowerGridUid;
        var refGrid = upperGrid ?? lowerGrid;
        if (!refGridUid.IsValid() || refGrid == null || refGrid.TileSize <= 0f)
        {
            RenderUnoccludedLookUpOverlay(handle, upperMapId, upperDepth);
            return;
        }

        var tileSize = refGrid.TileSize;
        var (_, _, refMatrix, refInvMatrix) = xformSys.GetWorldPositionRotationMatrixWithInv(refGridUid);
        var worldBounds = ComputeViewportWorldBox(_eye, _viewport);
        var localBounds = refInvMatrix.TransformBox(worldBounds);

        var minTileX = (int) MathF.Floor(localBounds.Left / tileSize) - 1;
        var minTileY = (int) MathF.Floor(localBounds.Bottom / tileSize) - 1;
        var maxTileX = (int) MathF.Floor(localBounds.Right / tileSize) + 1;
        var maxTileY = (int) MathF.Floor(localBounds.Top / tileSize) + 1;
        var tileBounds = new Box2i(minTileX, minTileY, maxTileX + 1, maxTileY + 1);

        var eyeLocalTilePos = Vector2.Transform(eyeWorldPos, refInvMatrix) / tileSize;
        var quantizedEye = new Vector2i((int) MathF.Round(eyeLocalTilePos.X * 16f), (int) MathF.Round(eyeLocalTilePos.Y * 16f));

        var alignedLowerGrid = lowerGridUid == refGridUid ||
                               (lowerGridUid.IsValid() &&
                                upperGridUid.IsValid() &&
                                zLevelsSys.TryGetDeckGridOffset(lowerGridUid, +1, out var checkUpper) &&
                                checkUpper == upperGridUid)
            ? (EntityUid?) lowerGridUid
            : null;
        var alignedLowerCache = alignedLowerGrid != null ? lowerCache : null;

        var lowerRev = alignedLowerCache?.Revision ?? 0;
        var upperRev = upperCache?.Revision ?? 0;

        if (_zLookUpVisLowerGrid != (alignedLowerGrid ?? EntityUid.Invalid) ||
            _zLookUpVisUpperGrid != upperGridUid ||
            _zLookUpVisQuantizedEye != quantizedEye ||
            _zLookUpVisTileBounds != tileBounds ||
            _zLookUpVisLowerRev != lowerRev ||
            _zLookUpVisUpperRev != upperRev)
        {
            tileVis.ComputeLookUpVisibility(
                alignedLowerGrid,
                alignedLowerCache,
                upperCache,
                eyeLocalTilePos,
                tileBounds,
                _zLookUpVisibleTiles,
                _zLookUpOccludedTiles);

            BuildLookUpTileRuns(_zLookUpVisibleTiles, tileSize, _zLookUpVisibleRuns);
            BuildLookUpTileRuns(_zLookUpOccludedTiles, tileSize, _zLookUpOccludedRuns);

            _zLookUpVisLowerGrid = alignedLowerGrid ?? EntityUid.Invalid;
            _zLookUpVisUpperGrid = upperGridUid;
            _zLookUpVisQuantizedEye = quantizedEye;
            _zLookUpVisTileBounds = tileBounds;
            _zLookUpVisLowerRev = lowerRev;
            _zLookUpVisUpperRev = upperRev;
        }

        // Only render upperAux when at least one upper-deck tile is actually visible from the player's view angle
        IClydeViewport? upperAux = null;
        ZCropRegion lookUpCrop = default;
        if (_zLookUpVisibleRuns.Count > 0)
            upperAux = RenderOrReuseLookUpAuxViewport(upperMapId, upperDepth, worldBounds, out lookUpCrop);

        var gridToViewport = Matrix3x2.Multiply(refMatrix, _viewport.GetWorldToLocalMatrix());
        var invVpW = 1f / Math.Max(1, _viewport.Size.X);
        var invVpH = 1f / Math.Max(1, _viewport.Size.Y);

        var occVertCount = BuildScreenQuadVertices(_zLookUpOccludedRuns, gridToViewport, invVpW, invVpH, Color.Black, ref _zLookUpOccVerts);
        var visVertCount = upperAux != null && lookUpCrop.CoverWidthPx > 0 && lookUpCrop.CoverHeightPx > 0
            ? BuildScreenQuadVertices(_zLookUpVisibleRuns, gridToViewport, invVpW, invVpH, Color.White, ref _zLookUpVisVerts)
            : 0;

        ShaderInstance? activeShader = null;
        if (visVertCount > 0)
        {
            var glOriginX = (float) lookUpCrop.LeftPx;
            var glOriginY = (float) (_viewport.Size.Y - (lookUpCrop.TopPx + lookUpCrop.CoverHeightPx));
            _zLookUpOverlayShader ??= _prototypeManager.Index<ShaderPrototype>(ZLookUpOverlayShaderId).InstanceUnique();
            _zLookUpOverlayShader.SetParameter("invViewportSize", new Vector2(invVpW, invVpH));
            _zLookUpOverlayShader.SetParameter("auxTexOriginPx", new Vector2(glOriginX, glOriginY));
            _zLookUpOverlayShader.SetParameter("invAuxTexSize", new Vector2(1f / lookUpCrop.CoverWidthPx, 1f / lookUpCrop.CoverHeightPx));
            _zLookUpOverlayShader.SetParameter("overlayAlpha", _zLookUpOverlayAlpha);
            _zLookUpOverlayShader.SetParameter("tintColor", ZLookUpOverlayTint);
            activeShader = _zLookUpOverlayShader;
        }

        handle.RenderInRenderTarget(_viewport.RenderTarget, () =>
        {
            var screen = handle.DrawingHandleScreen;
            screen.SetTransform(Matrix3x2.Identity);

            // 1. Fully black out roof-blocked, wall-blocked, and close/steep-angle occluded tiles
            if (occVertCount > 0)
            {
                screen.UseShader(null);
                screen.DrawPrimitives(
                    DrawPrimitiveTopology.TriangleList,
                    Texture.White,
                    _zLookUpOccVerts.AsSpan(0, occVertCount));
            }

            // 2. Composite Deck +1 strictly onto the visible openings & obtuse-angle revealed tiles
            if (visVertCount > 0 && upperAux != null)
            {
                screen.UseShader(activeShader);
                screen.DrawPrimitives(
                    DrawPrimitiveTopology.TriangleList,
                    upperAux.RenderTarget.Texture,
                    _zLookUpVisVerts.AsSpan(0, visVertCount));
                screen.UseShader(null);
            }
        }, clearColor: null);
    }

    private void RenderUnoccludedLookUpOverlay(IRenderHandle handle, MapId upperMapId, int upperDepth)
    {
        var worldBounds = ComputeViewportWorldBox(_eye!, _viewport!);
        var upperAux = RenderOrReuseLookUpAuxViewport(upperMapId, upperDepth, worldBounds, out var lookUpCrop);
        if (upperAux == null || lookUpCrop.CoverWidthPx <= 0 || lookUpCrop.CoverHeightPx <= 0)
            return;

        var glOriginX = (float) lookUpCrop.LeftPx;
        var glOriginY = (float) (_viewport!.Size.Y - (lookUpCrop.TopPx + lookUpCrop.CoverHeightPx));
        _zLookUpOverlayShader ??= _prototypeManager.Index<ShaderPrototype>(ZLookUpOverlayShaderId).InstanceUnique();
        _zLookUpOverlayShader.SetParameter("invViewportSize", new Vector2(1f / Math.Max(1, _viewport.Size.X), 1f / Math.Max(1, _viewport.Size.Y)));
        _zLookUpOverlayShader.SetParameter("auxTexOriginPx", new Vector2(glOriginX, glOriginY));
        _zLookUpOverlayShader.SetParameter("invAuxTexSize", new Vector2(1f / lookUpCrop.CoverWidthPx, 1f / lookUpCrop.CoverHeightPx));
        _zLookUpOverlayShader.SetParameter("overlayAlpha", _zLookUpOverlayAlpha);
        _zLookUpOverlayShader.SetParameter("tintColor", ZLookUpOverlayTint);

        var fullRect = UIBox2.FromDimensions(Vector2.Zero, _viewport.Size);
        var activeShader = _zLookUpOverlayShader;
        handle.RenderInRenderTarget(_viewport.RenderTarget, () =>
        {
            var screen = handle.DrawingHandleScreen;
            screen.SetTransform(Matrix3x2.Identity);
            screen.UseShader(activeShader);
            screen.DrawTextureRect(upperAux.RenderTarget.Texture, fullRect);
            screen.UseShader(null);
        }, clearColor: null);
    }

    private IClydeViewport? RenderOrReuseLookUpAuxViewport(
        MapId upperMapId,
        int upperDepth,
        Box2 worldBounds,
        out ZCropRegion lookUpCrop)
    {
        if (TryReuseCachedLookUpAux(upperMapId, out lookUpCrop))
        {
            if (PerfFpsTelemetrySystem.Enabled)
                PerfFpsTelemetrySystem.VpLookUpHit++;

            return _zUpperAuxViewport!;
        }

        if (PerfFpsTelemetrySystem.Enabled)
            PerfFpsTelemetrySystem.VpLookUpMiss++;

        var downscale = ComputeAuxDownscaleFactor();
        if (!TryComputeZCropRegion(worldBounds, downscale, _zUpperAuxViewport?.Size ?? Vector2i.Zero, ref _zLookUpShrinkStartTime, out lookUpCrop))
            return null;

        var upperAux = EnsureZAuxViewport(ref _zUpperAuxViewport, lookUpCrop.AuxSize, lookUpCrop.AuxRenderScale, "zlevels-lookup-upper-aux");
        _zAuxEye.CopyAlignedCroppedFrom(
            _eye!,
            upperMapId,
            upperDepth,
            lookUpCrop.CropCenterWorld,
            isPrimary: false,
            drawParallax: false);
        upperAux.ClearColor = new Color(0f, 0f, 0f, 0f);
        upperAux.Eye = _zAuxEye;

        ZLevelRenderContext.ActiveLightSource = null;
        upperAux.Render();

        _zLookUpCacheValid = true;
        _zLookUpCacheTime = _zAuxThrottleWatch.Elapsed.TotalSeconds;
        _zLookUpCacheMapId = upperMapId;
        _zLookUpCacheEyeRot = _eye!.Rotation;
        _zLookUpCacheEyeZoom = _eye.Zoom;
        _zLookUpCacheVpSize = _viewport!.Size;
        _zLookUpCacheVpScale = _viewport.RenderScale;
        _zLookUpCacheCenterWorld = lookUpCrop.CropCenterWorld;
        _zLookUpCacheCoverW = lookUpCrop.CoverWidthPx;
        _zLookUpCacheCoverH = lookUpCrop.CoverHeightPx;
        _zLookUpCacheAuxSize = lookUpCrop.AuxSize;
        _zLookUpCacheAuxRenderScale = lookUpCrop.AuxRenderScale;

        return upperAux;
    }

    private bool TryReuseCachedLookUpAux(MapId upperMapId, out ZCropRegion reprojCrop)
    {
        reprojCrop = default;
        if (!_zLookUpCacheValid || _viewport == null || _eye == null || _zUpperAuxViewport == null)
            return false;

        var nowSec = _zAuxThrottleWatch.Elapsed.TotalSeconds;
        if (nowSec - _zLookUpCacheTime >= _zAuxMinRenderIntervalSeconds)
            return false;

        if (_zLookUpCacheMapId != upperMapId ||
            MathF.Abs((float) (_eye.Rotation - _zLookUpCacheEyeRot)) >= 1e-4f ||
            Vector2.DistanceSquared(_eye.Zoom, _zLookUpCacheEyeZoom) >= 1e-6f ||
            _zLookUpCacheVpSize != _viewport.Size ||
            _zLookUpCacheVpScale != _viewport.RenderScale)
        {
            return false;
        }

        var curCenterPx = _viewport.WorldToLocal(_zLookUpCacheCenterWorld);
        var leftPx = (int) MathF.Round(curCenterPx.X - _zLookUpCacheCoverW * 0.5f);
        var topPx = (int) MathF.Round(curCenterPx.Y - _zLookUpCacheCoverH * 0.5f);

        var vpW = _viewport.Size.X;
        var vpH = _viewport.Size.Y;
        if (leftPx > 0 ||
            topPx > 0 ||
            leftPx + _zLookUpCacheCoverW < vpW ||
            topPx + _zLookUpCacheCoverH < vpH)
        {
            return false;
        }

        reprojCrop = new ZCropRegion(
            leftPx,
            topPx,
            _zLookUpCacheCoverW,
            _zLookUpCacheCoverH,
            0,
            0,
            vpW,
            vpH,
            _zLookUpCacheAuxSize,
            _zLookUpCacheAuxRenderScale,
            _zLookUpCacheCenterWorld);
        return true;
    }

    private static void BuildLookUpTileRuns(List<Vector2i> sortedTiles, float tileSize, List<Box2> output)
    {
        output.Clear();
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

            output.Add(new Box2(
                start.X * tileSize,
                start.Y * tileSize,
                (runEndX + 1) * tileSize,
                (start.Y + 1) * tileSize));
        }
    }

    private static int BuildScreenQuadVertices(
        List<Box2> localRuns,
        in Matrix3x2 gridToViewport,
        float invVpW,
        float invVpH,
        Color color,
        ref DrawVertexUV2DColor[] buffer)
    {
        var needed = localRuns.Count * 6;
        if (needed == 0)
            return 0;

        if (buffer.Length < needed)
            buffer = new DrawVertexUV2DColor[Math.Max(needed, buffer.Length * 2)];

        var v = 0;
        for (var i = 0; i < localRuns.Count; i++)
        {
            var box = localRuns[i];
            var p0 = Vector2.Transform(box.BottomLeft, gridToViewport);
            var p1 = Vector2.Transform(box.BottomRight, gridToViewport);
            var p2 = Vector2.Transform(box.TopRight, gridToViewport);
            var p3 = Vector2.Transform(box.TopLeft, gridToViewport);

            var uv0 = new Vector2(p0.X * invVpW, p0.Y * invVpH);
            var uv1 = new Vector2(p1.X * invVpW, p1.Y * invVpH);
            var uv2 = new Vector2(p2.X * invVpW, p2.Y * invVpH);
            var uv3 = new Vector2(p3.X * invVpW, p3.Y * invVpH);

            buffer[v++] = new DrawVertexUV2DColor(p0, uv0, color);
            buffer[v++] = new DrawVertexUV2DColor(p1, uv1, color);
            buffer[v++] = new DrawVertexUV2DColor(p2, uv2, color);

            buffer[v++] = new DrawVertexUV2DColor(p0, uv0, color);
            buffer[v++] = new DrawVertexUV2DColor(p2, uv2, color);
            buffer[v++] = new DrawVertexUV2DColor(p3, uv3, color);
        }

        return v;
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

    private int ComputeVisibleLowerDecksHash()
    {
        var hash = new HashCode();
        hash.Add(_visibleLowerDecks.Count);
        for (var i = 0; i < _visibleLowerDecks.Count; i++)
        {
            hash.Add(_visibleLowerDecks[i].MapUid);
            hash.Add(_visibleLowerDecks[i].Depth);
        }

        return hash.ToHashCode();
    }

    private bool TryComputeRequiredScreenBounds(Box2 worldAperture, float paddingPx, out float minX, out float minY, out float maxX, out float maxY)
    {
        minX = minY = maxX = maxY = 0f;
        if (_viewport == null || _viewport.Size.X <= 0 || _viewport.Size.Y <= 0)
            return false;

        var worldToLocal = _viewport.GetWorldToLocalMatrix();
        var c0 = Vector2.Transform(worldAperture.BottomLeft, worldToLocal);
        var c1 = Vector2.Transform(worldAperture.BottomRight, worldToLocal);
        var c2 = Vector2.Transform(worldAperture.TopLeft, worldToLocal);
        var c3 = Vector2.Transform(worldAperture.TopRight, worldToLocal);

        minX = MathF.Max(0f, MathF.Min(MathF.Min(c0.X, c1.X), MathF.Min(c2.X, c3.X)) - paddingPx);
        minY = MathF.Max(0f, MathF.Min(MathF.Min(c0.Y, c1.Y), MathF.Min(c2.Y, c3.Y)) - paddingPx);
        maxX = MathF.Min(_viewport.Size.X, MathF.Max(MathF.Max(c0.X, c1.X), MathF.Max(c2.X, c3.X)) + paddingPx);
        maxY = MathF.Min(_viewport.Size.Y, MathF.Max(MathF.Max(c0.Y, c1.Y), MathF.Max(c2.Y, c3.Y)) + paddingPx);
        return maxX > minX && maxY > minY;
    }

    private bool TryReuseCachedLowerStack(
        double nowSec,
        EntityUid currentMapUid,
        Box2 lowerApertureWorld,
        int deckHash,
        int openingsVersion,
        out ZCropRegion reprojCrop)
    {
        reprojCrop = default;
        if (!_zLowerCacheValid || _viewport == null || _eye == null || _zAuxViewport == null)
            return false;

        if (_zLowerCacheUsesStackTarget && _zLowerStackCache == null)
            return false;

        if (nowSec - _zLowerCacheTime >= _zAuxMinRenderIntervalSeconds)
            return false;

        if (_zLowerCacheCurrentMapUid != currentMapUid ||
            _zLowerCacheDeckCount != _visibleLowerDecks.Count ||
            _zLowerCacheDeckHash != deckHash ||
            _zLowerCacheOpeningsVersion != openingsVersion ||
            MathF.Abs((float) (_eye.Rotation - _zLowerCacheEyeRot)) >= 1e-4f ||
            Vector2.DistanceSquared(_eye.Zoom, _zLowerCacheEyeZoom) >= 1e-6f ||
            _zLowerCacheVpSize != _viewport.Size ||
            _zLowerCacheVpScale != _viewport.RenderScale ||
            MathF.Abs(_zLowerCacheDarkenAlpha - _zDarkenAlpha) >= 1e-5f)
        {
            return false;
        }

        if (!TryComputeRequiredScreenBounds(lowerApertureWorld, 2f, out var reqMinX, out var reqMinY, out var reqMaxX, out var reqMaxY))
            return false;

        var curCenterPx = _viewport.WorldToLocal(_zLowerCacheCenterWorld);
        var leftPx = (int) MathF.Round(curCenterPx.X - _zLowerCacheCoverW * 0.5f);
        var topPx = (int) MathF.Round(curCenterPx.Y - _zLowerCacheCoverH * 0.5f);

        if (leftPx > reqMinX ||
            topPx > reqMinY ||
            leftPx + _zLowerCacheCoverW < reqMaxX ||
            topPx + _zLowerCacheCoverH < reqMaxY)
        {
            return false;
        }

        var vpW = _viewport.Size.X;
        var vpH = _viewport.Size.Y;
        var copyLeft = Math.Max(0, leftPx);
        var copyTop = Math.Max(0, topPx);
        var copyRight = Math.Min(vpW, leftPx + _zLowerCacheCoverW);
        var copyBottom = Math.Min(vpH, topPx + _zLowerCacheCoverH);
        var copyW = copyRight - copyLeft;
        var copyH = copyBottom - copyTop;
        if (copyW <= 0 || copyH <= 0)
            return false;

        reprojCrop = new ZCropRegion(
            leftPx,
            topPx,
            _zLowerCacheCoverW,
            _zLowerCacheCoverH,
            copyLeft,
            copyTop,
            copyW,
            copyH,
            _zLowerCacheAuxSize,
            _zLowerCacheAuxRenderScale,
            _zLowerCacheCenterWorld);
        return true;
    }

    private bool TryReuseCachedStairAux(
        ZStairAuxCacheKind kind,
        MapId targetMapId,
        Box2 requiredWorldBox,
        out ZCropRegion reprojCrop)
    {
        reprojCrop = default;
        if (_zStairAuxCacheKind != kind || _viewport == null || _eye == null || _zStairAuxViewport == null)
            return false;

        var nowSec = _zAuxThrottleWatch.Elapsed.TotalSeconds;
        if (nowSec - _zStairAuxCacheTime >= _zAuxMinRenderIntervalSeconds)
            return false;

        if (_zStairAuxCacheMapId != targetMapId ||
            MathF.Abs((float) (_eye.Rotation - _zStairAuxCacheEyeRot)) >= 1e-4f ||
            Vector2.DistanceSquared(_eye.Zoom, _zStairAuxCacheEyeZoom) >= 1e-6f ||
            _zStairAuxCacheVpSize != _viewport.Size ||
            _zStairAuxCacheVpScale != _viewport.RenderScale)
        {
            return false;
        }

        if (!TryComputeRequiredScreenBounds(requiredWorldBox, 2f, out var reqMinX, out var reqMinY, out var reqMaxX, out var reqMaxY))
            return false;

        var curCenterPx = _viewport.WorldToLocal(_zStairAuxCacheCenterWorld);
        var leftPx = (int) MathF.Round(curCenterPx.X - _zStairAuxCacheCoverW * 0.5f);
        var topPx = (int) MathF.Round(curCenterPx.Y - _zStairAuxCacheCoverH * 0.5f);

        if (leftPx > reqMinX ||
            topPx > reqMinY ||
            leftPx + _zStairAuxCacheCoverW < reqMaxX ||
            topPx + _zStairAuxCacheCoverH < reqMaxY)
        {
            return false;
        }

        var vpW = _viewport.Size.X;
        var vpH = _viewport.Size.Y;
        var copyLeft = Math.Max(0, leftPx);
        var copyTop = Math.Max(0, topPx);
        var copyRight = Math.Min(vpW, leftPx + _zStairAuxCacheCoverW);
        var copyBottom = Math.Min(vpH, topPx + _zStairAuxCacheCoverH);
        var copyW = copyRight - copyLeft;
        var copyH = copyBottom - copyTop;
        if (copyW <= 0 || copyH <= 0)
            return false;

        reprojCrop = new ZCropRegion(
            leftPx,
            topPx,
            _zStairAuxCacheCoverW,
            _zStairAuxCacheCoverH,
            copyLeft,
            copyTop,
            copyW,
            copyH,
            _zStairAuxCacheAuxSize,
            _zStairAuxCacheAuxRenderScale,
            _zStairAuxCacheCenterWorld);
        if (PerfFpsTelemetrySystem.Enabled)
            PerfFpsTelemetrySystem.VpStairHit++;
        return true;
    }

    private void StoreStairAuxCache(ZStairAuxCacheKind kind, MapId targetMapId, in ZCropRegion crop)
    {
        if (_viewport == null || _eye == null)
            return;

        if (PerfFpsTelemetrySystem.Enabled)
            PerfFpsTelemetrySystem.VpStairMiss++;

        _zStairAuxCacheKind = kind;
        _zStairAuxCacheTime = _zAuxThrottleWatch.Elapsed.TotalSeconds;
        _zStairAuxCacheMapId = targetMapId;
        _zStairAuxCacheEyeRot = _eye.Rotation;
        _zStairAuxCacheEyeZoom = _eye.Zoom;
        _zStairAuxCacheVpSize = _viewport.Size;
        _zStairAuxCacheVpScale = _viewport.RenderScale;
        _zStairAuxCacheCenterWorld = crop.CropCenterWorld;
        _zStairAuxCacheCoverW = crop.CoverWidthPx;
        _zStairAuxCacheCoverH = crop.CoverHeightPx;
        _zStairAuxCacheAuxSize = crop.AuxSize;
        _zStairAuxCacheAuxRenderScale = crop.AuxRenderScale;
    }

    private bool TryComputeZCropRegion(
        Box2 worldAperture,
        int downscaleFactor,
        Vector2i existingAuxSize,
        ref double shrinkStartTime,
        out ZCropRegion crop)
    {
        crop = default;
        if (_viewport == null || _viewport.Size.X <= 0 || _viewport.Size.Y <= 0)
            return false;

        var vpW = _viewport.Size.X;
        var vpH = _viewport.Size.Y;
        var d = Math.Max(1, downscaleFactor);

        var worldToLocal = _viewport.GetWorldToLocalMatrix();
        var c0 = Vector2.Transform(worldAperture.BottomLeft, worldToLocal);
        var c1 = Vector2.Transform(worldAperture.BottomRight, worldToLocal);
        var c2 = Vector2.Transform(worldAperture.TopLeft, worldToLocal);
        var c3 = Vector2.Transform(worldAperture.TopRight, worldToLocal);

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

        // Extend the visible screen region by a world-space overscan margin on ALL 4 sides — including
        // past viewport borders — so world-space reprojection stays a cache hit across smooth movement frames
        // instead of missing every frame whenever an opening or exterior space touches a screen edge.
        ComputeOverscanPixels(d, out var overscanPxX, out var overscanPxY);
        var desiredMinX = clampedMinX - overscanPxX;
        var desiredMinY = clampedMinY - overscanPxY;
        var desiredMaxX = clampedMaxX + overscanPxX;
        var desiredMaxY = clampedMaxY + overscanPxY;

        var phaseX = 0;
        var phaseY = 0;
        if (d > 1)
            ComputeGridSnapPhase(d, out phaseX, out phaseY);

        var maxOverscanAuxX = (int) MathF.Ceiling(overscanPxX / d);
        var maxOverscanAuxY = (int) MathF.Ceiling(overscanPxY / d);
        var maxAuxW = Math.Max(1, (vpW + d - 1) / d + 2 * maxOverscanAuxX + (d > 1 ? 1 : 0));
        var maxAuxH = Math.Max(1, (vpH + d - 1) / d + 2 * maxOverscanAuxY + (d > 1 ? 1 : 0));

        var minLeftForSpan = AlignDownToPhase((int) MathF.Floor(desiredMinX), d, phaseX);
        var minTopForSpan = AlignDownToPhase((int) MathF.Floor(desiredMinY), d, phaseY);
        var maxRightPx = (int) MathF.Ceiling(desiredMaxX);
        var maxBottomPx = (int) MathF.Ceiling(desiredMaxY);

        var reqAuxW = Math.Clamp((maxRightPx - minLeftForSpan + d - 1) / d, 1, maxAuxW);
        var reqAuxH = Math.Clamp((maxBottomPx - minTopForSpan + d - 1) / d, 1, maxAuxH);

        // 64px bucketing with shrink hysteresis avoids FBO churn while moving AND prevents permanent
        // full-viewport locks after visiting open space / exterior roof decks.
        var baseW = existingAuxSize.X <= maxAuxW ? existingAuxSize.X : 0;
        var baseH = existingAuxSize.Y <= maxAuxH ? existingAuxSize.Y : 0;
        var reqBucketW = Math.Min(maxAuxW, RoundUpBucket(reqAuxW, ZAuxBucketPx));
        var reqBucketH = Math.Min(maxAuxH, RoundUpBucket(reqAuxH, ZAuxBucketPx));

        var nowSec = _zAuxThrottleWatch.Elapsed.TotalSeconds;
        int bucketW;
        int bucketH;
        if (baseW > 0 && baseH > 0 && (reqBucketW < baseW || reqBucketH < baseH))
        {
            if (shrinkStartTime < 0.0)
                shrinkStartTime = nowSec;

            if (nowSec - shrinkStartTime >= ZCropShrinkHysteresisSeconds)
            {
                bucketW = reqBucketW;
                bucketH = reqBucketH;
                shrinkStartTime = -1.0;
            }
            else
            {
                bucketW = Math.Min(maxAuxW, Math.Max(baseW, reqBucketW));
                bucketH = Math.Min(maxAuxH, Math.Max(baseH, reqBucketH));
            }
        }
        else
        {
            shrinkStartTime = -1.0;
            bucketW = Math.Min(maxAuxW, Math.Max(baseW, reqBucketW));
            bucketH = Math.Min(maxAuxH, Math.Max(baseH, reqBucketH));
        }

        var coverW = bucketW * d;
        var coverH = bucketH * d;

        var centerX = (clampedMinX + clampedMaxX) * 0.5f;
        var centerY = (clampedMinY + clampedMaxY) * 0.5f;

        var leftPx = ComputeAlignedCropOrigin(centerX, coverW, minLeftForSpan, maxRightPx, d, phaseX);
        var topPx = ComputeAlignedCropOrigin(centerY, coverH, minTopForSpan, maxBottomPx, d, phaseY);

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

    private void ComputeOverscanPixels(int downscaleFactor, out float overscanPxX, out float overscanPxY)
    {
        var d = Math.Max(1, downscaleFactor);
        var maxOverscanPx = ZCropMaxOverscanAuxPx * (float) d;
        if (_viewport == null || _eye == null)
        {
            overscanPxX = ZCropPaddingPx;
            overscanPxY = ZCropPaddingPx;
            return;
        }

        var zoomX = MathF.Max(0.1f, MathF.Abs(_eye.Zoom.X));
        var zoomY = MathF.Max(0.1f, MathF.Abs(_eye.Zoom.Y));
        var pxPerMeterX = (_viewport.RenderScale.X * EyeManager.PixelsPerMeter) / zoomX;
        var pxPerMeterY = (_viewport.RenderScale.Y * EyeManager.PixelsPerMeter) / zoomY;

        overscanPxX = Math.Clamp(ZCropOverscanTiles * pxPerMeterX, ZCropPaddingPx, maxOverscanPx);
        overscanPxY = Math.Clamp(ZCropOverscanTiles * pxPerMeterY, ZCropPaddingPx, maxOverscanPx);
    }

    internal static int ComputeAlignedCropOrigin(
        float center,
        int cover,
        int maxAllowedOrigin,
        int maxCoveredEdge,
        int d,
        int phase)
    {
        var minAllowedOrigin = AlignUpToPhase(maxCoveredEdge - cover, d, phase);
        if (minAllowedOrigin > maxAllowedOrigin)
            minAllowedOrigin = maxAllowedOrigin;

        var centered = (int) MathF.Floor(center - cover * 0.5f);
        var aligned = AlignDownToPhase(centered, d, phase);
        if (aligned < minAllowedOrigin && aligned + d <= maxAllowedOrigin)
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
