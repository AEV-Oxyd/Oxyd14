using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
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
    private const string ZLookUpOcclusionFadeShaderId = "ZLookUpOcclusionFade";
    private const float ZLookUpMaskBlurMultiplier = 78f;
    private const int ZLookUpMaskTileMargin = 3;
    private const double ZLookUpOverlayFadeInSeconds = 0.16;
    private const float ZCropPaddingPx = 16f;
    private const float ZCropOverscanTiles = 1.5f;
    private const int ZCropMaxOverscanAuxPx = 96;
    private const int ZAuxBucketPx = 64;
    private const int ZCopyTargetBucketPx = 128;
    private const double ZCropShrinkHysteresisSeconds = 1.5;
    private const float ZAuxGridPosEpsilonSq = 1e-6f;
    private const float ZAuxGridRotEpsilon = 1e-4f;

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
    private IRenderTexture? _zLookUpMaskTarget;
    private IRenderTexture? _zLookUpMaskBlurTarget;
    private ShaderInstance? _zDeckCompositeShader;
    private ShaderInstance? _zDeckLowerCompositeShader;
    private ShaderInstance? _zDeckCopyShader;
    private ShaderInstance? _zLookUpOverlayShader;
    private ShaderInstance? _zLookUpFadeShader;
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
    private ZAuxGridPoseStamp _zLowerCacheGridPose;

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
    private ZAuxGridPoseStamp _zStairAuxCacheGridPose;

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
    private ZAuxGridPoseStamp _zLookUpCacheGridPose;

    // Cached 3D view-angle Look-Up visibility weights & blurred fade-to-black mask buffers
    private EntityUid _zLookUpVisLowerGrid;
    private EntityUid _zLookUpVisUpperGrid;
    private Vector2i _zLookUpVisQuantizedEye;
    private Box2i _zLookUpVisTileBounds;
    private int _zLookUpVisLowerRev = -1;
    private int _zLookUpVisUpperRev = -1;
    private int _zLookUpVisVersion;
    private bool _zLookUpHasAnyVisible;
    private float[] _zLookUpWeightsScratch = Array.Empty<float>();
    private readonly List<(Box2 LocalBox, float Weight)> _zLookUpWeightedRuns = new(256);
    private DrawVertexUV2DColor[] _zLookUpMaskVerts = Array.Empty<DrawVertexUV2DColor>();
    private List<Entity<MapGridComponent>> _zLookUpGridsScratch = new(4);
    private bool _zLookUpMaskCacheValid;
    private Vector2i _zLookUpMaskCacheSize;
    private Matrix3x2 _zLookUpMaskCacheMatrix;
    private int _zLookUpMaskCacheVisVersion = -1;
    private Vector2 _zLookUpMaskCacheEyeZoom;
    private double _zLookUpOverlayActiveSince = -1.0;

    // Crop shrink hysteresis timers (prevents permanent high-water-mark full-screen lock)
    private double _zLowerShrinkStartTime = -1.0;
    private double _zStairShrinkStartTime = -1.0;
    private double _zLookUpShrinkStartTime = -1.0;
    private double _zCopyShrinkStartTime = -1.0;

    private readonly record struct ZAuxGridPoseStamp(
        EntityUid PrimaryGridUid,
        Vector2 PrimaryWorldPos,
        Angle PrimaryWorldRot,
        EntityUid TargetGridUid,
        Vector2 TargetWorldPos,
        Angle TargetWorldRot)
    {
        public bool Matches(in ZAuxGridPoseStamp other)
        {
            return PrimaryGridUid == other.PrimaryGridUid &&
                   TargetGridUid == other.TargetGridUid &&
                   Vector2.DistanceSquared(PrimaryWorldPos, other.PrimaryWorldPos) <= ZAuxGridPosEpsilonSq &&
                   MathF.Abs((float) Angle.ShortestDistance(PrimaryWorldRot, other.PrimaryWorldRot)) <= ZAuxGridRotEpsilon &&
                   Vector2.DistanceSquared(TargetWorldPos, other.TargetWorldPos) <= ZAuxGridPosEpsilonSq &&
                   MathF.Abs((float) Angle.ShortestDistance(TargetWorldRot, other.TargetWorldRot)) <= ZAuxGridRotEpsilon;
        }
    }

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

        _zLookUpMaskTarget?.Dispose();
        _zLookUpMaskTarget = null;

        _zLookUpMaskBlurTarget?.Dispose();
        _zLookUpMaskBlurTarget = null;

        _zDeckLowerCompositeShader?.Dispose();
        _zDeckLowerCompositeShader = null;

        _zLookUpOverlayShader?.Dispose();
        _zLookUpOverlayShader = null;

        _zLookUpFadeShader?.Dispose();
        _zLookUpFadeShader = null;

        _zMapSys = null;
        _zLevelsSys = null;
        _zOpeningCacheSys = null;
        _zTileVisibilitySys = null;
        _zTransformSys = null;
        _zLookUpSys = null;

        _zLowerCacheValid = false;
        _zLowerCacheGridPose = default;
        _zStairAuxCacheKind = ZStairAuxCacheKind.None;
        _zStairAuxCacheGridPose = default;
        _zLookUpCacheValid = false;
        _zLookUpCacheGridPose = default;
        _zLookUpMaskCacheValid = false;
        _zLookUpMaskCacheVisVersion = -1;
        _zLookUpOverlayActiveSince = -1.0;
        _zLookUpVisLowerRev = -1;
        _zLookUpVisUpperRev = -1;
        _zLookUpHasAnyVisible = false;
        _zLookUpWeightedRuns.Clear();
        _zLookUpGridsScratch.Clear();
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

        // Check Look-Up state before collecting stair portals so stair & ladder previews are cleanly suppressed
        // while looking up (both Overlay and EyeAbove modes).
        var lookUpSys = _zLookUpSys ??= _entityManager.System<ClientZLookUpSystem>();
        var isLookingUp = lookUpSys.IsViewportLookingUp(_eye.Position.MapId);

        if (isLookingUp)
            ClearVisibleStairPortals();
        else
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
        // above the player's head don't falsely hide nearby open skylights; RenderLookUpIfActive authoritatively
        // fades every roof-blocked, Deck 0 wall-blocked, and view-angle-occluded region smoothly to pure black.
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
            var t0 = prof ? sw.Elapsed.TotalMilliseconds : 0.0;
            try
            {
                _viewport.Render();
            }
            finally
            {
                _viewport.Eye = _eye;
            }

            var t1 = prof ? sw.Elapsed.TotalMilliseconds : 0.0;
            if (!isLookingUp)
                RenderStairPortals(handle, currentMapUid, hasReusableDeckNeg1: false, default);
            var t2 = prof ? sw.Elapsed.TotalMilliseconds : 0.0;
            if (!isLookingUp)
                RenderLadderPreview(handle, currentMapUid, hasReusableDeckNeg1: false, default);
            var t3 = prof ? sw.Elapsed.TotalMilliseconds : 0.0;
            RenderLookUpIfActive(handle, currentMapUid);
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
        var lowerGridPose = CaptureAuxGridPoseStamp(_visibleLowerDecks[0].MapId);
        var canReuseLowerCache = TryReuseCachedLowerStack(
            nowSec,
            currentMapUid,
            lowerApertureWorld,
            deckHash,
            openingsVersion,
            in lowerGridPose,
            out var lowerCrop);

        if (!canReuseLowerCache)
        {
            var downscale = ComputeAuxDownscaleFactor();
            var existingLowerAuxSize = _zAuxViewport?.Size ?? Vector2i.Zero;
            if (!TryComputeZCropRegion(lowerApertureWorld, downscale, existingLowerAuxSize, ref _zLowerShrinkStartTime, out lowerCrop))
            {
                _zLowerCacheValid = false;
                ResetPrevLowerLightCache();
                _viewport.Eye = primaryEyeForDeck0;
                _viewport.ClearColor = Color.Black;
                ZLevelRenderContext.ActiveLightSource = null;
                try
                {
                    _viewport.Render();
                }
                finally
                {
                    _viewport.Eye = savedEye;
                }

                if (!isLookingUp)
                {
                    RenderStairPortals(handle, currentMapUid, hasReusableDeckNeg1: false, default);
                    RenderLadderPreview(handle, currentMapUid, hasReusableDeckNeg1: false, default);
                }

                RenderLookUpIfActive(handle, currentMapUid);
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
        _viewport.Eye = primaryEyeForDeck0;
        try
        {
            _viewport.Render();
        }
        finally
        {
            ZLevelRenderContext.ActiveLightSource = null;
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
            _zLowerCacheGridPose = lowerGridPose;
        }

        // Phase 7 hook: composite bidirectional stair portals & ladder previews (suppressed while looking up!)
        var tStairStart = prof ? sw.Elapsed.TotalMilliseconds : 0.0;
        if (!isLookingUp)
            RenderStairPortals(handle, currentMapUid, hasReusableDeckNeg1: deckNeg1Rendered, lowerCrop);
        var tLadderStart = prof ? sw.Elapsed.TotalMilliseconds : 0.0;
        if (!isLookingUp)
            RenderLadderPreview(handle, currentMapUid, hasReusableDeckNeg1: deckNeg1Rendered, lowerCrop);
        var tLookUpStart = prof ? sw.Elapsed.TotalMilliseconds : 0.0;
        RenderLookUpIfActive(handle, currentMapUid);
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

    private void RenderLookUpIfActive(IRenderHandle handle, EntityUid currentMapUid)
    {
        if (_viewport == null || _eye == null || _eye.Position.MapId == MapId.Nullspace)
        {
            _zLookUpOverlayActiveSince = -1.0;
            return;
        }

        var lookUpSys = _zLookUpSys ??= _entityManager.System<ClientZLookUpSystem>();

        // Mode 0: Look-Up Overlay
        if (lookUpSys.TryGetLocalLookUpOverlay(out _, out var overlayUpperMapId, out var overlayUpperDepth, out var overlayLowerMapId) &&
            overlayLowerMapId == _eye.Position.MapId)
        {
            var now = _zAuxThrottleWatch.Elapsed.TotalSeconds;
            if (_zLookUpOverlayActiveSince < 0.0)
                _zLookUpOverlayActiveSince = now;

            var elapsed = Math.Max(0.0, now - _zLookUpOverlayActiveSince);
            var rawT = Math.Clamp((float) (elapsed / ZLookUpOverlayFadeInSeconds), 0f, 1f);
            var fadeStrength = rawT * rawT * (3f - 2f * rawT);

            if (!lookUpSys.ShouldApplyLookUpOcclusion(_eye))
            {
                RenderUnoccludedLookUpOverlay(handle, overlayUpperMapId, overlayUpperDepth, fadeStrength);
                return;
            }

            var xformSys = _zTransformSys ??= _entityManager.System<SharedTransformSystem>();
            var eyeWorldPos = _eye.Position.Position;
            if (_playerManager.LocalEntity is { Valid: true } localEnt &&
                _entityManager.TryGetComponent<TransformComponent>(localEnt, out var localXform) &&
                localXform.MapID == overlayLowerMapId)
            {
                eyeWorldPos = xformSys.GetWorldPosition(localXform);
            }

            RenderOccludedLookUp(
                handle,
                isOverlayMode: true,
                lowerMapId: overlayLowerMapId,
                upperMapId: overlayUpperMapId,
                upperDepth: overlayUpperDepth,
                playerWorldPos: eyeWorldPos,
                fadeStrength: fadeStrength);
            return;
        }

        _zLookUpOverlayActiveSince = -1.0;

        // Mode 1: Look-Up EyeAbove (normal players fade occluded regions smoothly to pure black; ghosts remain unoccluded)
        if (lookUpSys.ShouldApplyLookUpOcclusion(_eye) &&
            lookUpSys.TryGetLocalLookUpEyeAbove(out _, out var eyeLowerMapId, out _, out var eyeUpperMapId, out var playerWorldPos) &&
            eyeUpperMapId == _eye.Position.MapId)
        {
            RenderOccludedLookUp(
                handle,
                isOverlayMode: false,
                lowerMapId: eyeLowerMapId,
                upperMapId: eyeUpperMapId,
                upperDepth: 0,
                playerWorldPos: playerWorldPos,
                fadeStrength: 1f);
        }
    }

    private void RenderOccludedLookUp(
        IRenderHandle handle,
        bool isOverlayMode,
        MapId lowerMapId,
        MapId upperMapId,
        int upperDepth,
        Vector2 playerWorldPos,
        float fadeStrength)
    {
        if (_viewport == null || _eye == null)
            return;

        var mapSys = _zMapSys ??= _entityManager.System<SharedMapSystem>();
        var xformSys = _zTransformSys ??= _entityManager.System<SharedTransformSystem>();
        var zLevelsSys = _zLevelsSys ??= _entityManager.System<SharedZLevelsSystem>();
        var openingCache = _zOpeningCacheSys ??= _entityManager.System<ZOpeningCacheSystem>();
        var tileVis = _zTileVisibilitySys ??= _entityManager.System<TileVisibilitySystem>();

        var worldBounds = ComputeViewportWorldBox(_eye, _viewport);

        EntityUid lowerGridUid = EntityUid.Invalid;
        MapGridComponent? lowerGrid = null;
        ZOpeningCacheComponent? lowerCache = null;

        if (_playerManager.LocalEntity is { Valid: true } localEnt &&
            _entityManager.TryGetComponent<TransformComponent>(localEnt, out var localXform) &&
            localXform.MapID == lowerMapId &&
            localXform.GridUid is { Valid: true } playerGridUid &&
            _entityManager.TryGetComponent(playerGridUid, out lowerGrid) &&
            lowerGrid.TileSize > 0f)
        {
            lowerGridUid = playerGridUid;
            lowerCache = openingCache.EnsureCache(lowerGridUid, lowerGrid);
        }
        else if (mapSys.TryFindGridAt(lowerMapId, playerWorldPos, out var foundLowerUid, out lowerGrid) && lowerGrid.TileSize > 0f)
        {
            lowerGridUid = foundLowerUid;
            lowerCache = openingCache.EnsureCache(lowerGridUid, lowerGrid);
        }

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
        else if (mapSys.TryFindGridAt(upperMapId, playerWorldPos, out var foundUpperUid, out upperGrid) && upperGrid.TileSize > 0f)
        {
            upperGridUid = foundUpperUid;
            upperCache = openingCache.EnsureCache(upperGridUid, upperGrid);
        }
        else if (TryFindClosestGridInBounds(mapSys, xformSys, upperMapId, worldBounds, playerWorldPos, out var nearUpperUid, out upperGrid))
        {
            upperGridUid = nearUpperUid;
            upperCache = openingCache.EnsureCache(upperGridUid, upperGrid);
        }

        // If player is floating in space outside a station hull, still resolve Deck 0's grid so station walls occlude space behind them.
        if (!lowerGridUid.IsValid())
        {
            if (upperGridUid.IsValid() &&
                zLevelsSys.TryGetDeckGridOffset(upperGridUid, -1, out var sibLowerUid) &&
                _entityManager.TryGetComponent(sibLowerUid, out lowerGrid) &&
                lowerGrid.TileSize > 0f)
            {
                lowerGridUid = sibLowerUid;
                lowerCache = openingCache.EnsureCache(lowerGridUid, lowerGrid);
            }
            else if (TryFindClosestGridInBounds(mapSys, xformSys, lowerMapId, worldBounds, playerWorldPos, out var nearLowerUid, out lowerGrid))
            {
                lowerGridUid = nearLowerUid;
                lowerCache = openingCache.EnsureCache(lowerGridUid, lowerGrid);
            }
        }

        var refGridUid = upperGrid != null ? upperGridUid : lowerGridUid;
        var refGrid = upperGrid ?? lowerGrid;
        if (!refGridUid.IsValid() || refGrid == null || refGrid.TileSize <= 0f)
        {
            if (isOverlayMode)
                RenderUnoccludedLookUpOverlay(handle, upperMapId, upperDepth, fadeStrength);
            return;
        }

        var tileSize = refGrid.TileSize;
        var (_, _, refMatrix, refInvMatrix) = xformSys.GetWorldPositionRotationMatrixWithInv(refGridUid);
        var localBounds = refInvMatrix.TransformBox(worldBounds);

        var minTileX = (int) MathF.Floor(localBounds.Left / tileSize) - ZLookUpMaskTileMargin;
        var minTileY = (int) MathF.Floor(localBounds.Bottom / tileSize) - ZLookUpMaskTileMargin;
        var maxTileX = (int) MathF.Floor(localBounds.Right / tileSize) + ZLookUpMaskTileMargin;
        var maxTileY = (int) MathF.Floor(localBounds.Top / tileSize) + ZLookUpMaskTileMargin;
        var tileBounds = new Box2i(minTileX, minTileY, maxTileX + 1, maxTileY + 1);

        var eyeLocalTilePos = Vector2.Transform(playerWorldPos, refInvMatrix) / tileSize;
        var quantizedEye = new Vector2i((int) MathF.Round(eyeLocalTilePos.X * 16f), (int) MathF.Round(eyeLocalTilePos.Y * 16f));

        var isAlignedLower = lowerGridUid.IsValid() && lowerGrid != null &&
                             (lowerGridUid == refGridUid ||
                              (upperGridUid.IsValid() &&
                               ((zLevelsSys.TryGetDeckGridOffset(lowerGridUid, +1, out var checkUpper) && checkUpper == upperGridUid) ||
                                (MathF.Abs(lowerGrid.TileSize - refGrid.TileSize) < 1e-4f &&
                                 Vector2.DistanceSquared(xformSys.GetWorldPosition(lowerGridUid), xformSys.GetWorldPosition(refGridUid)) < 1e-3f &&
                                 MathF.Abs((float) Angle.ShortestDistance(xformSys.GetWorldRotation(lowerGridUid), xformSys.GetWorldRotation(refGridUid))) < 1e-3f))));
        var alignedLowerGrid = isAlignedLower ? (EntityUid?) lowerGridUid : null;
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
            var totalTiles = tileBounds.Width * tileBounds.Height;
            if (_zLookUpWeightsScratch.Length < totalTiles)
                _zLookUpWeightsScratch = new float[Math.Max(totalTiles, Math.Max(1024, _zLookUpWeightsScratch.Length * 2))];

            tileVis.ComputeLookUpVisibilityWeights(
                alignedLowerGrid,
                alignedLowerCache,
                upperCache,
                eyeLocalTilePos,
                tileBounds,
                _zLookUpWeightsScratch.AsSpan(0, totalTiles),
                out _zLookUpHasAnyVisible);

            BuildLookUpWeightedRuns(_zLookUpWeightsScratch, tileBounds, tileSize, _zLookUpWeightedRuns);

            _zLookUpVisLowerGrid = alignedLowerGrid ?? EntityUid.Invalid;
            _zLookUpVisUpperGrid = upperGridUid;
            _zLookUpVisQuantizedEye = quantizedEye;
            _zLookUpVisTileBounds = tileBounds;
            _zLookUpVisLowerRev = lowerRev;
            _zLookUpVisUpperRev = upperRev;
            _zLookUpVisVersion++;
        }

        var fullRect = UIBox2.FromDimensions(Vector2.Zero, _viewport.Size);

        // Sealed indoors fast path: zero visible tiles anywhere in view -> smoothly fade to pure black with 0 extra FBO work!
        if (!_zLookUpHasAnyVisible || _zLookUpWeightedRuns.Count == 0)
        {
            if (fadeStrength <= 0.0001f)
                return;

            handle.RenderInRenderTarget(_viewport.RenderTarget, () =>
            {
                var screen = handle.DrawingHandleScreen;
                screen.SetTransform(Matrix3x2.Identity);
                screen.UseShader(null);
                screen.DrawRect(fullRect, Color.Black.WithAlpha(fadeStrength));
            }, clearColor: null);
            return;
        }

        var downscale = ComputeAuxDownscaleFactor();
        var maskDiv = Math.Max(2, downscale * 2);
        var maskSize = new Vector2i(
            Math.Max(1, (_viewport.Size.X + maskDiv - 1) / maskDiv),
            Math.Max(1, (_viewport.Size.Y + maskDiv - 1) / maskDiv));
        EnsureZLookUpMaskTargets(maskSize);

        var gridToViewport = Matrix3x2.Multiply(refMatrix, _viewport.GetWorldToLocalMatrix());
        var maskScale = new Vector2((float) maskSize.X / _viewport.Size.X, (float) maskSize.Y / _viewport.Size.Y);
        var gridToMask = Matrix3x2.Multiply(gridToViewport, Matrix3x2.CreateScale(maskScale));

        if (!_zLookUpMaskCacheValid ||
            _zLookUpMaskCacheSize != maskSize ||
            _zLookUpMaskCacheMatrix != gridToMask ||
            _zLookUpMaskCacheVisVersion != _zLookUpVisVersion ||
            Vector2.DistanceSquared(_zLookUpMaskCacheEyeZoom, _eye.Zoom) >= 1e-6f)
        {
            var maskVertCount = BuildLookUpMaskQuadVertices(_zLookUpWeightedRuns, gridToMask, ref _zLookUpMaskVerts);
            handle.RenderInRenderTarget(_zLookUpMaskTarget!, () =>
            {
                var screen = handle.DrawingHandleScreen;
                screen.SetTransform(Matrix3x2.Identity);
                screen.UseShader(null);
                if (maskVertCount > 0)
                {
                    screen.DrawPrimitives(
                        DrawPrimitiveTopology.TriangleList,
                        Texture.White,
                        _zLookUpMaskVerts.AsSpan(0, maskVertCount));
                }
            }, clearColor: Color.Black);

            _clyde.BlurRenderTarget(_viewport, _zLookUpMaskTarget!, _zLookUpMaskBlurTarget!, _eye, ZLookUpMaskBlurMultiplier);

            _zLookUpMaskCacheValid = true;
            _zLookUpMaskCacheSize = maskSize;
            _zLookUpMaskCacheMatrix = gridToMask;
            _zLookUpMaskCacheVisVersion = _zLookUpVisVersion;
            _zLookUpMaskCacheEyeZoom = _eye.Zoom;
        }

        IClydeViewport? upperAux = null;
        ShaderInstance? activeOverlayShader = null;
        if (isOverlayMode)
        {
            upperAux = RenderOrReuseLookUpAuxViewport(upperMapId, upperDepth, worldBounds, out var lookUpCrop);
            if (upperAux != null && lookUpCrop.CoverWidthPx > 0 && lookUpCrop.CoverHeightPx > 0)
            {
                var invVpW = 1f / Math.Max(1, _viewport.Size.X);
                var invVpH = 1f / Math.Max(1, _viewport.Size.Y);
                var glOriginX = (float) lookUpCrop.LeftPx;
                var glOriginY = (float) (_viewport.Size.Y - (lookUpCrop.TopPx + lookUpCrop.CoverHeightPx));
                _zLookUpOverlayShader ??= _prototypeManager.Index<ShaderPrototype>(ZLookUpOverlayShaderId).InstanceUnique();
                _zLookUpOverlayShader.SetParameter("visibilityMask", _zLookUpMaskTarget!.Texture);
                _zLookUpOverlayShader.SetParameter("useVisibilityMask", 1f);
                _zLookUpOverlayShader.SetParameter("invViewportSize", new Vector2(invVpW, invVpH));
                _zLookUpOverlayShader.SetParameter("auxTexOriginPx", new Vector2(glOriginX, glOriginY));
                _zLookUpOverlayShader.SetParameter("invAuxTexSize", new Vector2(1f / lookUpCrop.CoverWidthPx, 1f / lookUpCrop.CoverHeightPx));
                _zLookUpOverlayShader.SetParameter("overlayAlpha", _zLookUpOverlayAlpha * fadeStrength);
                _zLookUpOverlayShader.SetParameter("tintColor", ZLookUpOverlayTint);
                activeOverlayShader = _zLookUpOverlayShader;
            }
        }

        _zLookUpFadeShader ??= _prototypeManager.Index<ShaderPrototype>(ZLookUpOcclusionFadeShaderId).InstanceUnique();
        _zLookUpFadeShader.SetParameter("fadeStrength", fadeStrength);
        var activeFadeShader = _zLookUpFadeShader;
        var maskTexture = _zLookUpMaskTarget!.Texture;

        handle.RenderInRenderTarget(_viewport.RenderTarget, () =>
        {
            var screen = handle.DrawingHandleScreen;
            screen.SetTransform(Matrix3x2.Identity);

            // 1. In Overlay mode, composite Deck +1 gated by the soft visibility mask
            if (activeOverlayShader != null && upperAux != null)
            {
                screen.UseShader(activeOverlayShader);
                screen.DrawTextureRect(upperAux.RenderTarget.Texture, fullRect);
            }

            // 2. Smoothly multiply occluded areas down into pure black across the blurred mask gradient
            screen.UseShader(activeFadeShader);
            screen.DrawTextureRect(maskTexture, fullRect);
            screen.UseShader(null);
        }, clearColor: null);
    }

    private void EnsureZLookUpMaskTargets(Vector2i maskSize)
    {
        if (_zLookUpMaskTarget != null && _zLookUpMaskTarget.Size != maskSize)
        {
            _zLookUpMaskTarget.Dispose();
            _zLookUpMaskTarget = null;
            _zLookUpMaskCacheValid = false;
        }

        if (_zLookUpMaskBlurTarget != null && _zLookUpMaskBlurTarget.Size != maskSize)
        {
            _zLookUpMaskBlurTarget.Dispose();
            _zLookUpMaskBlurTarget = null;
            _zLookUpMaskCacheValid = false;
        }

        _zLookUpMaskTarget ??= _clyde.CreateRenderTarget(
            maskSize,
            new RenderTargetFormatParameters(RenderTargetColorFormat.Rgba8, hasDepthStencil: false),
            new TextureSampleParameters { Filter = true },
            name: "zlevels-lookup-mask");

        _zLookUpMaskBlurTarget ??= _clyde.CreateRenderTarget(
            maskSize,
            new RenderTargetFormatParameters(RenderTargetColorFormat.Rgba8, hasDepthStencil: false),
            new TextureSampleParameters { Filter = true },
            name: "zlevels-lookup-mask-blur");
    }

    private bool TryFindClosestGridInBounds(
        SharedMapSystem mapSys,
        SharedTransformSystem xformSys,
        MapId mapId,
        Box2 worldBounds,
        Vector2 refPos,
        out EntityUid bestGridUid,
        [NotNullWhen(true)] out MapGridComponent? bestGrid)
    {
        bestGridUid = EntityUid.Invalid;
        bestGrid = null;

        _zLookUpGridsScratch.Clear();
        mapSys.FindGridsIntersecting(mapId, worldBounds, ref _zLookUpGridsScratch, approx: true);
        if (_zLookUpGridsScratch.Count == 0)
            return false;

        var bestDistSq = float.PositiveInfinity;
        for (var i = 0; i < _zLookUpGridsScratch.Count; i++)
        {
            var (uid, grid) = _zLookUpGridsScratch[i];
            if (grid.TileSize <= 0f)
                continue;

            var gridPos = xformSys.GetWorldPosition(uid);
            var distSq = Vector2.DistanceSquared(gridPos, refPos);
            if (distSq < bestDistSq)
            {
                bestDistSq = distSq;
                bestGridUid = uid;
                bestGrid = grid;
            }
        }

        _zLookUpGridsScratch.Clear();
        return bestGridUid.IsValid() && bestGrid != null;
    }

    private void RenderUnoccludedLookUpOverlay(IRenderHandle handle, MapId upperMapId, int upperDepth, float fadeStrength)
    {
        if (fadeStrength <= 0.0001f)
            return;

        var worldBounds = ComputeViewportWorldBox(_eye!, _viewport!);
        var upperAux = RenderOrReuseLookUpAuxViewport(upperMapId, upperDepth, worldBounds, out var lookUpCrop);
        if (upperAux == null || lookUpCrop.CoverWidthPx <= 0 || lookUpCrop.CoverHeightPx <= 0)
            return;

        var glOriginX = (float) lookUpCrop.LeftPx;
        var glOriginY = (float) (_viewport!.Size.Y - (lookUpCrop.TopPx + lookUpCrop.CoverHeightPx));
        _zLookUpOverlayShader ??= _prototypeManager.Index<ShaderPrototype>(ZLookUpOverlayShaderId).InstanceUnique();
        _zLookUpOverlayShader.SetParameter("visibilityMask", Texture.White);
        _zLookUpOverlayShader.SetParameter("useVisibilityMask", 0f);
        _zLookUpOverlayShader.SetParameter("invViewportSize", new Vector2(1f / Math.Max(1, _viewport.Size.X), 1f / Math.Max(1, _viewport.Size.Y)));
        _zLookUpOverlayShader.SetParameter("auxTexOriginPx", new Vector2(glOriginX, glOriginY));
        _zLookUpOverlayShader.SetParameter("invAuxTexSize", new Vector2(1f / lookUpCrop.CoverWidthPx, 1f / lookUpCrop.CoverHeightPx));
        _zLookUpOverlayShader.SetParameter("overlayAlpha", _zLookUpOverlayAlpha * fadeStrength);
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
        var lookUpGridPose = CaptureAuxGridPoseStamp(upperMapId);
        if (TryReuseCachedLookUpAux(upperMapId, in lookUpGridPose, out lookUpCrop))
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
        _zLookUpCacheGridPose = lookUpGridPose;

        return upperAux;
    }

    private bool TryReuseCachedLookUpAux(MapId upperMapId, in ZAuxGridPoseStamp gridPose, out ZCropRegion reprojCrop)
    {
        reprojCrop = default;
        if (!_zLookUpCacheValid || _viewport == null || _eye == null || _zUpperAuxViewport == null)
            return false;

        var nowSec = _zAuxThrottleWatch.Elapsed.TotalSeconds;
        if (nowSec - _zLookUpCacheTime >= _zAuxMinRenderIntervalSeconds)
            return false;

        if (_zLookUpCacheMapId != upperMapId ||
            !_zLookUpCacheGridPose.Matches(in gridPose) ||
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

    private static void BuildLookUpWeightedRuns(
        float[] weights,
        Box2i tileBounds,
        float tileSize,
        List<(Box2 LocalBox, float Weight)> output)
    {
        output.Clear();
        var width = tileBounds.Width;
        var height = tileBounds.Height;
        if (width <= 0 || height <= 0)
            return;

        for (var ry = 0; ry < height; ry++)
        {
            var ty = tileBounds.Bottom + ry;
            var rowOffset = ry * width;
            var rx = 0;
            while (rx < width)
            {
                var w = weights[rowOffset + rx];
                if (w <= 0f)
                {
                    rx++;
                    continue;
                }

                var startX = rx;
                rx++;
                while (rx < width && MathF.Abs(weights[rowOffset + rx] - w) < 1e-4f)
                    rx++;

                var box = new Box2(
                    (tileBounds.Left + startX) * tileSize,
                    ty * tileSize,
                    (tileBounds.Left + rx) * tileSize,
                    (ty + 1) * tileSize);
                output.Add((box, w));
            }
        }
    }

    private static int BuildLookUpMaskQuadVertices(
        List<(Box2 LocalBox, float Weight)> weightedRuns,
        in Matrix3x2 gridToMask,
        ref DrawVertexUV2DColor[] buffer)
    {
        var needed = weightedRuns.Count * 6;
        if (needed == 0)
            return 0;

        if (buffer.Length < needed)
            buffer = new DrawVertexUV2DColor[Math.Max(needed, buffer.Length * 2)];

        var v = 0;
        for (var i = 0; i < weightedRuns.Count; i++)
        {
            var (box, weight) = weightedRuns[i];
            var col = new Color(weight, weight, weight, 1f);
            var p0 = Vector2.Transform(box.BottomLeft, gridToMask);
            var p1 = Vector2.Transform(box.BottomRight, gridToMask);
            var p2 = Vector2.Transform(box.TopRight, gridToMask);
            var p3 = Vector2.Transform(box.TopLeft, gridToMask);

            buffer[v++] = new DrawVertexUV2DColor(p0, Vector2.Zero, col);
            buffer[v++] = new DrawVertexUV2DColor(p1, Vector2.Zero, col);
            buffer[v++] = new DrawVertexUV2DColor(p2, Vector2.Zero, col);

            buffer[v++] = new DrawVertexUV2DColor(p0, Vector2.Zero, col);
            buffer[v++] = new DrawVertexUV2DColor(p2, Vector2.Zero, col);
            buffer[v++] = new DrawVertexUV2DColor(p3, Vector2.Zero, col);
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
        in ZAuxGridPoseStamp gridPose,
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
            !_zLowerCacheGridPose.Matches(in gridPose) ||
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

        var gridPose = CaptureAuxGridPoseStamp(targetMapId);
        if (_zStairAuxCacheMapId != targetMapId ||
            !_zStairAuxCacheGridPose.Matches(in gridPose) ||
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
        _zStairAuxCacheGridPose = CaptureAuxGridPoseStamp(targetMapId);
    }

    private EntityUid ResolvePrimaryAuxRefGrid()
    {
        if (_eye == null || _eye.Position.MapId == MapId.Nullspace)
            return EntityUid.Invalid;

        if (_playerManager.LocalEntity is { Valid: true } localEnt &&
            _entityManager.TryGetComponent<TransformComponent>(localEnt, out var localXform) &&
            localXform.MapID == _eye.Position.MapId &&
            localXform.GridUid is { Valid: true } playerGrid)
        {
            return playerGrid;
        }

        var mapSys = _zMapSys ??= _entityManager.System<SharedMapSystem>();
        return mapSys.TryFindGridAt(_eye.Position.MapId, _eye.Position.Position, out var foundGrid, out _)
            ? foundGrid
            : EntityUid.Invalid;
    }

    private ZAuxGridPoseStamp CaptureAuxGridPoseStamp(MapId targetMapId)
    {
        if (_eye == null)
            return default;

        var xformSys = _zTransformSys ??= _entityManager.System<SharedTransformSystem>();
        var primaryGrid = ResolvePrimaryAuxRefGrid();
        var primaryPos = Vector2.Zero;
        var primaryRot = Angle.Zero;
        if (primaryGrid.IsValid())
            (primaryPos, primaryRot) = xformSys.GetWorldPositionRotation(primaryGrid);

        var targetGrid = EntityUid.Invalid;
        var targetPos = Vector2.Zero;
        var targetRot = Angle.Zero;
        if (targetMapId != MapId.Nullspace)
        {
            var mapSys = _zMapSys ??= _entityManager.System<SharedMapSystem>();
            if (mapSys.TryFindGridAt(targetMapId, _eye.Position.Position, out var foundTarget, out _))
            {
                targetGrid = foundTarget;
                (targetPos, targetRot) = xformSys.GetWorldPositionRotation(targetGrid);
            }
        }

        return new ZAuxGridPoseStamp(primaryGrid, primaryPos, primaryRot, targetGrid, targetPos, targetRot);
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
        var refGrid = ResolvePrimaryAuxRefGrid();
        if (refGrid.IsValid())
        {
            var xformSys = _zTransformSys ??= _entityManager.System<SharedTransformSystem>();
            refWorldPos = xformSys.GetWorldPosition(refGrid);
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

    partial void ClearVisibleStairPortals();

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
