using System;
using System.Collections.Generic;
using System.Numerics;
using Content.Client.Graphics;
using Content.Shared._Oxyd.ZLevels.Components;
using Content.Shared._Oxyd.ZLevels.Systems;
using Content.Shared.Light.Components;
using Robust.Client.Graphics;
using Robust.Shared.Enums;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;

namespace Content.Client.Light;

/// <summary>
/// Handles an enlarged lighting target so content can use large blur radii.
/// </summary>
public sealed partial class BeforeLightTargetOverlay : Overlay
{
    public override OverlaySpace Space => OverlaySpace.BeforeLighting;

    [Dependency] private IClyde _clyde = default!;
    [Dependency] private IEntityManager _entManager = default!;

    private readonly SharedMapSystem _mapSystem;
    private readonly SharedTransformSystem _xformSystem;
    private readonly ZOpeningCacheSystem _openingCache;
    private readonly EntityQuery<MapLightComponent> _mapLightQuery;
    private readonly EntityQuery<SpaceLightComponent> _spaceLightQuery;
    private readonly EntityQuery<MultiZGridDeckComponent> _deckQuery;
    private List<Entity<MapGridComponent>> _gridsScratch = new(4);

    private readonly OverlayResourceCache<CachedResources> _resources = new();

    private bool _clearLightTargetToBlackOnly;

    public Box2Rotated EnlargedBounds;

    /// <summary>
    /// True when the enlarged light target pipeline (roof shadows / tile emission / blur / blit) is active
    /// for the current viewport pass. False on space maps with no <see cref="MapLightComponent"/> and no
    /// <see cref="TileEmissionComponent"/> entities, eliminating redundant FBO binds and 70px blur passes.
    /// </summary>
    public bool IsActiveForCurrentPass { get; private set; }

    /// <summary>
    /// In metres
    /// </summary>
    private float _skirting = 2f;

    public const int ContentZIndex = -10;

    public BeforeLightTargetOverlay()
    {
        IoCManager.InjectDependencies(this);
        _mapSystem = _entManager.System<SharedMapSystem>();
        _xformSystem = _entManager.System<SharedTransformSystem>();
        _openingCache = _entManager.System<ZOpeningCacheSystem>();
        _mapLightQuery = _entManager.GetEntityQuery<MapLightComponent>();
        _spaceLightQuery = _entManager.GetEntityQuery<SpaceLightComponent>();
        _deckQuery = _entManager.GetEntityQuery<MultiZGridDeckComponent>();
        ZIndex = ContentZIndex;
    }

    protected override bool BeforeDraw(in OverlayDrawArgs args)
    {
        var hasMapLight = _mapLightQuery.HasComp(args.MapUid);
        var hasTileEmission = _entManager.Count<TileEmissionComponent>() > 0;
        var active = args.Viewport.Eye != null && (hasMapLight || hasTileEmission);
        _clearLightTargetToBlackOnly = false;

        // On space-lit Multi-Z maps with zero tile emitters, if a MultiZGridDeckComponent completely covers
        // EnlargedBounds with non-space floor tiles, RoofOverlay would paint 100% of EnlargedLightTarget solid black.
        // Skip the 10-pass starlight blur/clamp chain and clear LightRenderTarget directly to black instead
        // (Clyde pre-clears LightRenderTarget to MapLightComponent.AmbientLightColor = starlight before overlays run).
        if (active &&
            hasMapLight &&
            !hasTileEmission &&
            _spaceLightQuery.HasComp(args.MapUid))
        {
            var viewport = args.Viewport;
            var lightSize = viewport.LightRenderTarget.Size;
            var worldSkirting = ComputeWorldSkirtingHalfMargin(
                viewport.Size,
                lightSize,
                viewport.RenderScale,
                viewport.Eye?.Zoom ?? Vector2.One,
                _skirting);
            var enlarged = args.WorldBounds.Enlarged(worldSkirting);

            if (IsSpaceAreaFullyCoveredByDeck(args.MapId, enlarged))
            {
                active = false;
                _clearLightTargetToBlackOnly = true;
            }
        }

        IsActiveForCurrentPass = active;

        if (!IsActiveForCurrentPass)
        {
            var res = _resources.GetForViewport(args.Viewport, static _ => new CachedResources());
            res.HasAmbientThisFrame = false;
            res.LastRenderedMapId = args.MapId;
        }

        return IsActiveForCurrentPass || _clearLightTargetToBlackOnly;
    }

    private bool IsSpaceAreaFullyCoveredByDeck(MapId mapId, in Box2Rotated enlargedBounds)
    {
        _gridsScratch.Clear();
        _mapSystem.FindGridsIntersecting(mapId, enlargedBounds, ref _gridsScratch, approx: true);

        for (var i = 0; i < _gridsScratch.Count; i++)
        {
            var grid = _gridsScratch[i];
            if (!_deckQuery.HasComp(grid.Owner))
                continue;

            var invMatrix = _xformSystem.GetInvWorldMatrix(grid.Owner);
            var localBounds = invMatrix.TransformBox(enlargedBounds);
            if (_openingCache.IsLocalBoundsCoveredByNonSpace(grid.Owner, grid.Comp, localBounds))
            {
                _gridsScratch.Clear();
                return true;
            }
        }

        _gridsScratch.Clear();
        return false;
    }

    protected override void Draw(in OverlayDrawArgs args)
    {
        if (_clearLightTargetToBlackOnly)
        {
            args.WorldHandle.RenderInRenderTarget(args.Viewport.LightRenderTarget, static () => { }, Color.Black);
            return;
        }

        // Code is weird but I don't think engine should be enlarging the lighting render target arbitrarily either, maybe via cvar?
        // The problem is the blur has no knowledge of pixels outside the viewport so with a large enough blur radius you get sampling issues.
        var viewport = args.Viewport;
        var lightSize = viewport.LightRenderTarget.Size;
        var size = lightSize + (int) (_skirting * EyeManager.PixelsPerMeter);
        var worldSkirting = ComputeWorldSkirtingHalfMargin(
            viewport.Size,
            lightSize,
            viewport.RenderScale,
            viewport.Eye?.Zoom ?? Vector2.One,
            _skirting);
        EnlargedBounds = args.WorldBounds.Enlarged(worldSkirting);

        var res = _resources.GetForViewport(viewport, static _ => new CachedResources());

        // This just exists to copy the lightrendertarget and write back to it.
        if (res.EnlargedLightTarget?.Size != size)
        {
            res.EnlargedLightTarget?.Dispose();
            res.EnlargedLightTarget = _clyde
                .CreateRenderTarget(size, new RenderTargetFormatParameters(RenderTargetColorFormat.Rgba8Srgb), name: "enlarged-light-copy");
        }

        res.HasAmbientThisFrame = _entManager.HasComponent<MapLightComponent>(args.MapUid);
        res.LastRenderedMapId = args.MapId;
        res.LastLightSize = lightSize;

        args.WorldHandle.RenderInRenderTarget(res.EnlargedLightTarget,
            () =>
            {
            }, _clyde.GetClearColor(args.MapUid));
    }

    /// <summary>
    /// Retrieves the blurred ambient light texture most recently generated for <paramref name="viewport"/>
    /// (together with the GL UV sub-region corresponding to its <c>LightRenderTarget</c>), allowing cross-Z
    /// light transmission to subtract map-level starlight/sunlight and transmit only real local light sources.
    /// </summary>
    public bool TryGetAmbientTexture(
        IClydeViewport viewport,
        MapId expectedMapId,
        Vector2i expectedLightSize,
        out Texture? texture,
        out Vector2 uvOffset,
        out Vector2 uvScale)
    {
        texture = null;
        uvOffset = Vector2.Zero;
        uvScale = Vector2.One;

        var res = _resources.GetForViewport(viewport, static _ => new CachedResources());
        if (!res.HasAmbientThisFrame ||
            res.LastRenderedMapId != expectedMapId ||
            res.EnlargedLightTarget == null ||
            res.LastLightSize != expectedLightSize ||
            expectedLightSize.X <= 0 ||
            expectedLightSize.Y <= 0)
        {
            return false;
        }

        var enlargedSize = res.EnlargedLightTarget.Size;
        if (enlargedSize.X < expectedLightSize.X || enlargedSize.Y < expectedLightSize.Y)
            return false;

        ComputeAmbientSubUv(enlargedSize, expectedLightSize, out uvOffset, out uvScale);
        texture = res.EnlargedLightTarget.Texture;
        return true;
    }

    internal static float ComputeWorldSkirtingHalfMargin(
        Vector2i viewportSize,
        Vector2i lightSize,
        Vector2 renderScale,
        Vector2 eyeZoom,
        float skirtingMeters)
    {
        var baseHalf = skirtingMeters * 0.5f;
        if (viewportSize.X <= 0 || viewportSize.Y <= 0 || lightSize.X <= 0 || lightSize.Y <= 0)
            return baseHalf;

        var lightScaleX = lightSize.X / (float) viewportSize.X;
        var lightScaleY = lightSize.Y / (float) viewportSize.Y;
        var scaleX = MathF.Max(1e-4f, renderScale.X * lightScaleX);
        var scaleY = MathF.Max(1e-4f, renderScale.Y * lightScaleY);
        var halfSkirtingPx = (int) (skirtingMeters * EyeManager.PixelsPerMeter) * 0.5f;
        var worldHalfX = (halfSkirtingPx / (scaleX * EyeManager.PixelsPerMeter)) * MathF.Abs(eyeZoom.X);
        var worldHalfY = (halfSkirtingPx / (scaleY * EyeManager.PixelsPerMeter)) * MathF.Abs(eyeZoom.Y);
        return MathF.Max(baseHalf, MathF.Max(worldHalfX, worldHalfY));
    }

    internal static void ComputeAmbientSubUv(
        Vector2i enlargedSize,
        Vector2i lightSize,
        out Vector2 uvOffset,
        out Vector2 uvScale)
    {
        var diff = enlargedSize - lightSize;
        var halfDiff = diff / 2;
        uvOffset = new Vector2(
            halfDiff.X / (float) enlargedSize.X,
            (enlargedSize.Y - halfDiff.Y - lightSize.Y) / (float) enlargedSize.Y);
        uvScale = new Vector2(
            lightSize.X / (float) enlargedSize.X,
            lightSize.Y / (float) enlargedSize.Y);
    }

    internal CachedResources GetCachedForViewport(IClydeViewport viewport)
    {
        return _resources.GetForViewport(viewport,
            static _ => throw new InvalidOperationException(
                "Expected BeforeLightTargetOverlay to have created its resources"));
    }

    protected override void DisposeBehavior()
    {
        _resources.Dispose();

        base.DisposeBehavior();
    }

    internal sealed class CachedResources : IDisposable
    {
        public IRenderTexture EnlargedLightTarget = default!;
        public bool HasAmbientThisFrame;
        public MapId LastRenderedMapId;
        public Vector2i LastLightSize;

        public void Dispose()
        {
            EnlargedLightTarget?.Dispose();
        }
    }
}
