using System;
using System.Collections.Generic;
using System.Numerics;
using Content.Client.Graphics;
using Content.Client.Light;
using Content.Shared._Oxyd.ZLevels.Components;
using Content.Shared._Oxyd.ZLevels.Systems;
using Robust.Client.ComponentTrees;
using Robust.Client.GameObjects;
using Robust.Client.Graphics;
using Robust.Shared;
using Robust.Shared.ComponentTrees;
using Robust.Shared.Configuration;
using Robust.Shared.Enums;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;
using Robust.Shared.Physics;
using Robust.Shared.Prototypes;

namespace Content.Client._Oxyd.ZLevels.Rendering;

/// <summary>
/// Efficiently transmits lighting across adjacent Z-levels through open/transparent floor tiles
/// (<c>OpenSpace</c>, <c>StairwellOpen</c>, <c>FloorGlass</c>, <c>Lattice</c>, and exterior space) during
/// <see cref="OverlaySpace.BeforeLighting"/>:
/// <list type="bullet">
///   <item><b>Above -&gt; Below (Deck 0 -&gt; Deck -n)</b>: samples Deck 0's already-rendered <c>LightRenderTarget</c>
///         (preserving soft shadows, flashlight masks, and sunlight), masked to open tiles and softly blurred.</item>
///   <item><b>Below -&gt; Above (Deck -1 -&gt; Deck 0)</b>: world-space reprojects Deck -1's <c>LightRenderTarget</c>
///         through Deck 0's open tiles so brightly lit lower levels cast a warm upward glow onto rims/glass.</item>
///   <item><b>Overhead (Deck +1 -&gt; Current Deck)</b>: evaluates overhead <c>PointLightComponent</c>s on <c>MapAbove</c>
///         with tile-LOS occlusion through <c>MapAbove</c>'s open tiles (zero extra viewport render pass).</item>
/// </list>
/// Each direction subtracts the opposite deck's injected light buffer so bidirectional transmission has zero
/// feedback loop or oscillation.
/// </summary>
public sealed partial class ZLightTransmissionOverlay : Overlay
{
    [Dependency] private IClyde _clyde = default!;
    [Dependency] private IConfigurationManager _cfg = default!;
    [Dependency] private ILightManager _lightManager = default!;
    [Dependency] private IPrototypeManager _proto = default!;

    private readonly IEntityManager _entManager;
    private readonly SharedMapSystem _mapSystem;
    private readonly SharedTransformSystem _xformSystem;
    private readonly SharedZLevelsSystem _zLevels;
    private readonly ZOpeningCacheSystem _openingCache;
    private readonly LightTreeSystem _lightTree;

    private readonly EntityQuery<MapGridComponent> _gridQuery;
    private readonly EntityQuery<MapComponent> _mapQuery;
    private readonly EntityQuery<ZMapComponent> _zMapQuery;
    private readonly EntityQuery<MultiZGridDeckComponent> _deckQuery;
    private readonly EntityQuery<TransformComponent> _xformQuery;

    private static readonly ProtoId<ShaderPrototype> TransmitShaderId = "ZLightTransmit";
    private static readonly ProtoId<ShaderPrototype> TransmitPointShaderId = "ZLightTransmitPoint";
    private static readonly ProtoId<ShaderPrototype> TransmitAddShaderId = "ZLightTransmitAdd";
    private static readonly ProtoId<ShaderPrototype> TransmitMaxShaderId = "ZLightTransmitMax";
    private static readonly ProtoId<ShaderPrototype> CopyShaderId = "ZDeckCopy";

    /// <summary>
    /// Runs strictly after <see cref="AfterLightTargetOverlay"/> (-6) and <see cref="SunShadowOverlay"/> (-5)
    /// and before <c>NightVisionOverlay</c> (0), adding transmitted light on top of both space and planet lighting.
    /// </summary>
    public const int ContentZIndex = AfterLightTargetOverlay.ContentZIndex + 2;

    private const float DownwardTransmitFactor = 0.62f;
    private const float UpwardTransmitFactor = 0.42f;
    private const float OverheadPointTransmitFactor = 0.62f;
    private const float OverheadVerticalHeightSq = 1.6f * 1.6f;
    private const float MaxSourceLuminance = 1.35f;
    private const float SpreadBlurMultiplier = 42f;
    private const float BlurMarginMeters = 1.25f;
    private const int MaxOverheadLights = 24;

    private readonly OverlayResourceCache<CachedResources> _resources = new();
    private List<Entity<MapGridComponent>> _gridsScratch = new(8);
    private List<Entity<MapGridComponent>> _midGridsScratch = new(8);
    private readonly List<ZOpeningCacheComponent> _intermediateCachesScratch = new(4);
    private readonly List<OverheadLightEntry> _overheadLightsScratch = new(32);
    private readonly List<Vector2i> _overheadOpenTilesScratch = new(128);
    private readonly List<(int LightIndex, int VertOffset, int VertCount)> _overheadBatchesScratch = new(32);
    private DrawVertexUV2DColor[] _quadVertices = new DrawVertexUV2DColor[512];
    private int _quadVertexCount;
    private DrawVertexUV2DColor[] _opaqueMaskVertices = new DrawVertexUV2DColor[512];
    private int _opaqueMaskVertexCount;

    private ShaderInstance? _transmitShader;
    private readonly ShaderInstance?[] _transmitPointShaders = new ShaderInstance?[MaxOverheadLights];
    private ShaderInstance? _transmitAddShader;
    private ShaderInstance? _transmitMaxShader;
    private ShaderInstance? _copyShader;
    private float _maxLightRadius = 16f;

    public override OverlaySpace Space => OverlaySpace.BeforeLighting;

    public ZLightTransmissionOverlay(IEntityManager entManager)
    {
        _entManager = entManager;
        IoCManager.InjectDependencies(this);

        _mapSystem = _entManager.System<SharedMapSystem>();
        _xformSystem = _entManager.System<SharedTransformSystem>();
        _zLevels = _entManager.System<SharedZLevelsSystem>();
        _openingCache = _entManager.System<ZOpeningCacheSystem>();
        _lightTree = _entManager.System<LightTreeSystem>();

        _gridQuery = _entManager.GetEntityQuery<MapGridComponent>();
        _mapQuery = _entManager.GetEntityQuery<MapComponent>();
        _zMapQuery = _entManager.GetEntityQuery<ZMapComponent>();
        _deckQuery = _entManager.GetEntityQuery<MultiZGridDeckComponent>();
        _xformQuery = _entManager.GetEntityQuery<TransformComponent>();

        _cfg.OnValueChanged(CVars.MaxLightRadius, OnMaxLightRadiusChanged, true);
        ZIndex = ContentZIndex;
    }

    protected override bool BeforeDraw(in OverlayDrawArgs args)
    {
        if (!_lightManager.Enabled || !_lightManager.DrawLighting || args.Viewport.Eye == null)
            return false;

        if (args.MapId == MapId.Nullspace || !args.MapUid.IsValid())
            return false;

        if (!_zMapQuery.TryComp(args.MapUid, out var zMap))
            return false;

        // Early-out when there is neither an active cross-Z light source nor a deck above to transmit overhead lights.
        if (ZLevelRenderContext.ActiveLightSource == null &&
            (args.Viewport.Eye is OxydZEye { IsPrimary: false } || zMap.MapAbove == null))
        {
            var res = _resources.GetForViewport(args.Viewport, static _ => new CachedResources());
            res.HasTransmittedThisFrame = false;
            res.HasUpwardTransmittedThisFrame = false;
            res.UseUpwardOnlyTarget = false;
            res.LastRenderedMapId = args.MapId;
            return false;
        }

        return true;
    }

    protected override void Draw(in OverlayDrawArgs args)
    {
        var viewport = args.Viewport;
        var eye = viewport.Eye;
        if (eye == null)
            return;

        var res = _resources.GetForViewport(viewport, static _ => new CachedResources());
        res.HasTransmittedThisFrame = false;
        res.HasUpwardTransmittedThisFrame = false;
        res.UseUpwardOnlyTarget = false;
        res.LastRenderedMapId = args.MapId;

        var lightSize = viewport.LightRenderTarget.Size;
        if (lightSize.X <= 0 || lightSize.Y <= 0)
            return;

        var lightScale = lightSize / (Vector2) viewport.Size;
        var scale = viewport.RenderScale * lightScale;
        var targetWorldToLocal = viewport.LightRenderTarget.GetWorldToLocalMatrix(eye, scale);
        var expandedWorldBounds = args.WorldBounds.Enlarged(BlurMarginMeters);
        var expandedWorldAabb = expandedWorldBounds.CalcBoundingBox();

        var isAuxLowerPass = eye is OxydZEye { IsPrimary: false };
        var activeSource = ZLevelRenderContext.ActiveLightSource;

        var wroteAnyLight = false;
        var wroteUpwardLight = false;

        // 1) Lightmap-based transmission from ScalingViewport's active adjacent deck:
        //    - Downward (Deck 0 -> Deck -n) on lower aux passes
        //    - Upward (Deck -1 -> Deck 0) on the primary Deck 0 pass
        if (activeSource is { } source &&
            source.SourceLightSize.X > 0 &&
            source.SourceLightSize.Y > 0)
        {
            _quadVertexCount = 0;
            _opaqueMaskVertexCount = 0;

            if (source.IsDownwardFromAbove)
            {
                CollectOpenTileQuadsForDownwardTransmission(
                    source.SourceMapUid,
                    source.SourceMapId,
                    source.DepthSteps,
                    expandedWorldBounds,
                    expandedWorldAabb,
                    targetWorldToLocal,
                    source.SourceWorldToLocal,
                    source.SourceLightSize);
            }
            else
            {
                CollectOpenTileQuadsForUpwardTransmission(
                    args.MapId,
                    expandedWorldBounds,
                    expandedWorldAabb,
                    targetWorldToLocal,
                    source.SourceWorldToLocal,
                    source.SourceLightSize);
            }

            if (_quadVertexCount > 0)
            {
                EnsureScratchTargets(res, lightSize);
                _transmitShader ??= _proto.Index(TransmitShaderId).InstanceUnique();

                var transmitScale = source.IsDownwardFromAbove
                    ? MathF.Pow(DownwardTransmitFactor, Math.Max(1, source.DepthSteps))
                    : UpwardTransmitFactor;

                _transmitShader.SetParameter("sourceLightMap", source.SourceLightTexture);
                _transmitShader.SetParameter("subtractLightMap", source.SubtractLightTexture ?? source.SourceLightTexture);
                _transmitShader.SetParameter("ambientLightMap", source.AmbientLightTexture ?? source.SourceLightTexture);
                _transmitShader.SetParameter("hasSubtractMap", source.SubtractLightTexture != null ? 1f : 0f);
                _transmitShader.SetParameter("hasAmbientMap", source.AmbientLightTexture != null ? 1f : 0f);
                _transmitShader.SetParameter("ambientUvOffset", source.AmbientUvOffset);
                _transmitShader.SetParameter("ambientUvScale", source.AmbientUvScale);
                _transmitShader.SetParameter("clampOverscan", source.IsDownwardFromAbove ? 1f : 0f);
                _transmitShader.SetParameter("transmitScale", transmitScale);
                _transmitShader.SetParameter("maxSourceLuminance", MaxSourceLuminance);

                var shader = _transmitShader;
                var vertCount = _quadVertexCount;
                var opaqueMaskVertCount = _opaqueMaskVertexCount;
                ShaderInstance? maskShader = null;
                if (opaqueMaskVertCount > 0)
                    maskShader = _copyShader ??= _proto.Index(CopyShaderId).Instance();

                var screen = args.RenderHandle.DrawingHandleScreen;
                args.WorldHandle.RenderInRenderTarget(res.TransmittedTarget!, () =>
                {
                    screen.UseShader(shader);
                    screen.DrawPrimitives(
                        DrawPrimitiveTopology.TriangleList,
                        Texture.White,
                        _quadVertices.AsSpan(0, vertCount));
                    if (opaqueMaskVertCount > 0 && maskShader != null)
                    {
                        screen.UseShader(maskShader);
                        screen.DrawPrimitives(
                            DrawPrimitiveTopology.TriangleList,
                            Texture.White,
                            _opaqueMaskVertices.AsSpan(0, opaqueMaskVertCount));
                    }
                    screen.UseShader(null);
                }, Color.Black);

                wroteAnyLight = true;
                if (!source.IsDownwardFromAbove)
                {
                    wroteUpwardLight = true;
                    res.HasUpwardTransmittedThisFrame = true;
                }
            }
        }

        // 2) Overhead PointLight transmission from MapAbove -> Current Deck (primary viewport only):
        //    Works even when _visibleLowerDecks is empty (e.g. standing on Deck -1 or under a Deck +1 skylight/atrium)
        //    with zero extra Viewport.Render() passes and tile-LOS wall occlusion on MapAbove!
        var separatedUpwardTarget = false;
        if (!isAuxLowerPass &&
            _zLevels.TryGetMapOffset(args.MapUid, 1, out var mapAboveUid) &&
            _mapQuery.TryComp(mapAboveUid, out var mapAboveComp) &&
            mapAboveComp.LightingEnabled)
        {
            wroteAnyLight |= DrawOverheadPointLightsFromMapAbove(
                args,
                res,
                lightSize,
                mapAboveComp.MapId,
                expandedWorldBounds,
                expandedWorldAabb,
                targetWorldToLocal,
                hasUpwardLight: wroteUpwardLight,
                out separatedUpwardTarget);
        }

        if (!wroteAnyLight)
            return;

        // Softly spread transmitted light ~0.75 tiles around open shafts (strictly < 1.0 tile so it
        // never leaks through a 1-tile solid wall) and composite onto LightRenderTarget using per-channel
        // max so transmitted light and starlight/ambient light take the brighter value instead of stacking.
        _clyde.BlurRenderTarget(viewport, res.TransmittedTarget!, res.BlurTarget!, eye, SpreadBlurMultiplier);

        _copyShader ??= _proto.Index(CopyShaderId).Instance();
        _transmitMaxShader ??= _proto.Index(TransmitMaxShaderId).InstanceUnique();
        var copyShader = _copyShader;
        var maxShader = _transmitMaxShader;
        var fullLightRect = UIBox2.FromDimensions(Vector2.Zero, lightSize);
        var blitScreen = args.RenderHandle.DrawingHandleScreen;

        // When both Deck -1 upward light and Deck +1 overhead point lights are present on Deck 0,
        // UpwardOnlyTarget holds the blurred Deck -1 upward light alone (so Deck -1 only subtracts its own
        // upward contribution, never Deck +1's overhead lights). Combine them into TransmittedTarget now.
        if (separatedUpwardTarget && res.UpwardOnlyTarget != null)
        {
            _transmitAddShader ??= _proto.Index(TransmitAddShaderId).Instance();
            var addShader = _transmitAddShader;
            args.WorldHandle.RenderInRenderTarget(res.TransmittedTarget!, () =>
            {
                blitScreen.UseShader(addShader);
                blitScreen.DrawTextureRect(res.UpwardOnlyTarget.Texture, fullLightRect);
                blitScreen.UseShader(null);
            }, clearColor: null);

            res.UseUpwardOnlyTarget = true;
        }

        // Snapshot current LightRenderTarget into BlurTarget (now unused after blur) to avoid feedback loop.
        args.WorldHandle.RenderInRenderTarget(res.BlurTarget!, () =>
        {
            blitScreen.UseShader(copyShader);
            blitScreen.DrawTextureRect(viewport.LightRenderTarget.Texture, fullLightRect);
            blitScreen.UseShader(null);
        }, clearColor: null);

        maxShader.SetParameter("baseLightMap", res.BlurTarget!.Texture);
        args.WorldHandle.RenderInRenderTarget(viewport.LightRenderTarget, () =>
        {
            blitScreen.UseShader(maxShader);
            blitScreen.DrawTextureRect(res.TransmittedTarget!.Texture, fullLightRect);
            blitScreen.UseShader(null);
        }, clearColor: null);

        res.HasTransmittedThisFrame = true;
    }

    protected override void DisposeBehavior()
    {
        _cfg.UnsubValueChanged(CVars.MaxLightRadius, OnMaxLightRadiusChanged);
        _transmitShader?.Dispose();
        _transmitShader = null;
        for (var i = 0; i < _transmitPointShaders.Length; i++)
        {
            _transmitPointShaders[i]?.Dispose();
            _transmitPointShaders[i] = null;
        }
        _transmitAddShader = null;
        _transmitMaxShader?.Dispose();
        _transmitMaxShader = null;
        _copyShader = null;
        _resources.Dispose();
        _gridsScratch.Clear();
        _midGridsScratch.Clear();
        _intermediateCachesScratch.Clear();
        _overheadLightsScratch.Clear();
        _overheadOpenTilesScratch.Clear();
        base.DisposeBehavior();
    }

    /// <summary>
    /// Retrieves the blurred transmitted light texture most recently injected into <paramref name="viewport"/>
    /// so the adjacent deck can subtract it to guarantee mathematically zero feedback loop.
    /// </summary>
    public bool TryGetTransmittedTexture(
        IClydeViewport viewport,
        MapId expectedMapId,
        bool requireUpwardOnly,
        out Texture? texture)
    {
        texture = null;
        var res = _resources.GetForViewport(viewport, static _ => new CachedResources());
        if (!res.HasTransmittedThisFrame || res.LastRenderedMapId != expectedMapId || res.TransmittedTarget == null)
            return false;

        if (requireUpwardOnly)
        {
            if (!res.HasUpwardTransmittedThisFrame)
                return false;

            texture = res.UseUpwardOnlyTarget
                ? res.UpwardOnlyTarget?.Texture
                : res.TransmittedTarget.Texture;
            return texture != null;
        }

        texture = res.TransmittedTarget.Texture;
        return true;
    }

    internal static Vector3 ComputeTransmittedSourceLight(
        Vector3 src,
        Vector3 subtract,
        bool hasSubtract,
        Vector3 ambient,
        bool hasAmbient,
        float transmitScale,
        float maxSourceLuminance)
    {
        var baseBg = Vector3.Zero;
        if (hasSubtract)
            baseBg = Vector3.Max(baseBg, subtract);

        if (hasAmbient)
            baseBg = Vector3.Max(baseBg, ambient);

        var effective = Vector3.Max(Vector3.Zero, src - baseBg);
        effective = Vector3.Min(effective, new Vector3(maxSourceLuminance));
        return effective * transmitScale;
    }

    internal static bool ShouldUseSingleGridFastPath(int upperGridCount, bool intermediatesAlignedSingleGrid)
    {
        return upperGridCount == 1 && intermediatesAlignedSingleGrid;
    }

    private void OnMaxLightRadiusChanged(float value)
    {
        _maxLightRadius = MathF.Max(1f, value);
    }

    private void EnsureScratchTargets(CachedResources res, Vector2i size)
    {
        if (res.TransmittedTarget == null || res.TransmittedTarget.Size != size)
        {
            res.TransmittedTarget?.Dispose();
            res.TransmittedTarget = _clyde.CreateLightRenderTarget(size, "zlight-transmit-target", depthStencil: false);
        }

        if (res.BlurTarget == null || res.BlurTarget.Size != size)
        {
            res.BlurTarget?.Dispose();
            res.BlurTarget = _clyde.CreateLightRenderTarget(size, "zlight-transmit-blur", depthStencil: false);
        }
    }

    private void EnsureUpwardOnlyTarget(CachedResources res, Vector2i size)
    {
        if (res.UpwardOnlyTarget == null || res.UpwardOnlyTarget.Size != size)
        {
            res.UpwardOnlyTarget?.Dispose();
            res.UpwardOnlyTarget = _clyde.CreateLightRenderTarget(size, "zlight-transmit-upward-only", depthStencil: false);
        }
    }

    private void CollectOpenTileQuadsForDownwardTransmission(
        EntityUid upperMapUid,
        MapId upperMapId,
        int depthSteps,
        in Box2Rotated worldBounds,
        in Box2 worldAabb,
        in Matrix3x2 targetWorldToLocal,
        in Matrix3x2 sourceWorldToLocal,
        Vector2i sourceLightSize)
    {
        _opaqueMaskVertexCount = 0;
        _gridsScratch.Clear();
        _mapSystem.FindGridsIntersecting(upperMapId, worldAabb, ref _gridsScratch, approx: true);

        // Fast exact single-grid path: upper map has 1 intersecting grid and all intermediate decks
        // have at most its aligned sibling MultiZGridDeckComponent grid. Emits only disjoint open tiles
        // so sealed rooms exit with 0 vertices and skip FBO/blur work altogether.
        if (_gridsScratch.Count == 1 &&
            TryCollectAlignedSingleGridIntermediateCaches(
                upperMapUid,
                _gridsScratch[0].Owner,
                depthSteps,
                worldAabb,
                _intermediateCachesScratch))
        {
            var upperGrid = _gridsScratch[0];
            var tileSize = upperGrid.Comp.TileSize;
            if (tileSize > 0f)
            {
                var upperCache = _openingCache.EnsureCache(upperGrid.Owner, upperGrid.Comp);
                EmitOpenTileQuadsForGrid(
                    upperGrid.Owner,
                    upperCache,
                    _intermediateCachesScratch,
                    tileSize,
                    worldBounds,
                    includeUnallocatedChunks: true,
                    targetWorldToLocal,
                    sourceWorldToLocal,
                    sourceLightSize);
            }

            _gridsScratch.Clear();
            _intermediateCachesScratch.Clear();
            return;
        }

        // Early-out if any single blocking grid on upperMapId completely seals worldBounds with opaque tiles.
        for (var g = 0; g < _gridsScratch.Count; g++)
        {
            var upperGrid = _gridsScratch[g];
            if (upperGrid.Comp.TileSize <= 0f)
                continue;

            var localBounds = _xformSystem.GetInvWorldMatrix(upperGrid.Owner).TransformBox(worldBounds);
            if (!_openingCache.HasAnyOpeningInLocalBounds(upperGrid.Owner, upperGrid.Comp, localBounds))
            {
                _gridsScratch.Clear();
                _intermediateCachesScratch.Clear();
                return;
            }
        }

        // General multi-grid / unaligned-deck path:
        // Downward openness across multiple grids is an intersection (open iff NO grid on upperMapId
        // or any intermediate deck has an opaque tile there), never an additive sum over each grid's
        // unallocated space. Emit one full-aperture transmission quad, then punch out opaque tiles
        // (~OpenTileMask) for every intersecting grid on upperMapId and every intermediate deck.
        EmitWorldQuad(
            worldBounds.BottomLeft,
            worldBounds.BottomRight,
            worldBounds.TopRight,
            worldBounds.TopLeft,
            targetWorldToLocal,
            sourceWorldToLocal,
            sourceLightSize);

        for (var g = 0; g < _gridsScratch.Count; g++)
        {
            var upperGrid = _gridsScratch[g];
            var tileSize = upperGrid.Comp.TileSize;
            if (tileSize <= 0f)
                continue;

            var upperCache = _openingCache.EnsureCache(upperGrid.Owner, upperGrid.Comp);
            EmitOpaqueTileMaskQuadsForGrid(upperGrid.Owner, upperCache, tileSize, worldBounds, targetWorldToLocal);
        }

        for (var step = 1; step < depthSteps; step++)
        {
            if (!_zLevels.TryGetMapOffset(upperMapUid, -step, out var midMapUid) ||
                !_mapQuery.TryComp(midMapUid, out var midMapComp))
            {
                break;
            }

            _midGridsScratch.Clear();
            _mapSystem.FindGridsIntersecting(midMapComp.MapId, worldAabb, ref _midGridsScratch, approx: true);
            for (var g = 0; g < _midGridsScratch.Count; g++)
            {
                var midGrid = _midGridsScratch[g];
                var tileSize = midGrid.Comp.TileSize;
                if (tileSize <= 0f)
                    continue;

                var localBounds = _xformSystem.GetInvWorldMatrix(midGrid.Owner).TransformBox(worldBounds);
                if (!_openingCache.HasAnyOpeningInLocalBounds(midGrid.Owner, midGrid.Comp, localBounds))
                {
                    // An intermediate deck grid completely seals worldBounds: zero downward transmission reaches this depth.
                    _quadVertexCount = 0;
                    _opaqueMaskVertexCount = 0;
                    _gridsScratch.Clear();
                    _midGridsScratch.Clear();
                    _intermediateCachesScratch.Clear();
                    return;
                }

                var midCache = _openingCache.EnsureCache(midGrid.Owner, midGrid.Comp);
                EmitOpaqueTileMaskQuadsForGrid(midGrid.Owner, midCache, tileSize, worldBounds, targetWorldToLocal);
            }
        }

        _gridsScratch.Clear();
        _midGridsScratch.Clear();
        _intermediateCachesScratch.Clear();
    }

    private bool TryCollectAlignedSingleGridIntermediateCaches(
        EntityUid upperMapUid,
        EntityUid upperGridUid,
        int depthSteps,
        in Box2 worldAabb,
        List<ZOpeningCacheComponent> intermediateCaches)
    {
        intermediateCaches.Clear();
        if (depthSteps < 2)
            return true;

        var hasDeck = _deckQuery.HasComp(upperGridUid);
        for (var step = 1; step < depthSteps; step++)
        {
            if (!_zLevels.TryGetMapOffset(upperMapUid, -step, out var midMapUid) ||
                !_mapQuery.TryComp(midMapUid, out var midMapComp))
            {
                break;
            }

            _midGridsScratch.Clear();
            _mapSystem.FindGridsIntersecting(midMapComp.MapId, worldAabb, ref _midGridsScratch, approx: true);
            if (_midGridsScratch.Count == 0)
                continue;

            if (!hasDeck ||
                _midGridsScratch.Count > 1 ||
                !_zLevels.TryGetDeckGridOffset(upperGridUid, -step, out var expectedSiblingUid) ||
                _midGridsScratch[0].Owner != expectedSiblingUid)
            {
                _midGridsScratch.Clear();
                intermediateCaches.Clear();
                return false;
            }

            intermediateCaches.Add(_openingCache.EnsureCache(_midGridsScratch[0].Owner, _midGridsScratch[0].Comp));
        }

        _midGridsScratch.Clear();
        return true;
    }

    private void EmitOpaqueTileMaskQuadsForGrid(
        EntityUid gridUid,
        ZOpeningCacheComponent cache,
        float tileSize,
        in Box2Rotated worldBounds,
        in Matrix3x2 targetWorldToLocal)
    {
        if (!cache.HasAnyTiles || cache.Chunks.Count == 0)
            return;

        var (_, _, gridMatrix, gridInvMatrix) = _xformSystem.GetWorldPositionRotationMatrixWithInv(gridUid);
        var localBounds = gridInvMatrix.TransformBox(worldBounds);

        var chunkEnum = cache.EnumerateChunksInLocalBounds(localBounds, tileSize, clampToGridBounds: true, includeMissingChunks: false);
        while (chunkEnum.MoveNext(out var slice))
        {
            var opaqueMask = ~slice.Chunk.OpenTileMask;
            if (opaqueMask == 0UL)
                continue;

            if (opaqueMask == ulong.MaxValue)
            {
                var x0 = (slice.ChunkBaseX + slice.Lx0) * tileSize;
                var y0 = (slice.ChunkBaseY + slice.Ly0) * tileSize;
                var x1 = (slice.ChunkBaseX + slice.Lx1 + 1) * tileSize;
                var y1 = (slice.ChunkBaseY + slice.Ly1 + 1) * tileSize;
                EmitOpaqueMaskLocalRectQuad(x0, y0, x1, y1, gridMatrix, targetWorldToLocal);
                continue;
            }

            for (var ly = slice.Ly0; ly <= slice.Ly1; ly++)
            {
                var rowBits = ZOpeningChunk.GetRowBits(opaqueMask, ly, slice.Lx0, slice.Lx1);
                if (rowBits == 0u)
                    continue;

                var y0 = (slice.ChunkBaseY + ly) * tileSize;
                var y1 = y0 + tileSize;

                var x = slice.Lx0;
                while (x <= slice.Lx1)
                {
                    if ((rowBits & (1u << x)) == 0u)
                    {
                        x++;
                        continue;
                    }

                    var runStart = x;
                    while (x <= slice.Lx1 && (rowBits & (1u << x)) != 0u)
                        x++;

                    var x0 = (slice.ChunkBaseX + runStart) * tileSize;
                    var x1 = (slice.ChunkBaseX + x) * tileSize;
                    EmitOpaqueMaskLocalRectQuad(x0, y0, x1, y1, gridMatrix, targetWorldToLocal);
                }
            }
        }
    }

    private void EmitOpaqueMaskLocalRectQuad(
        float x0,
        float y0,
        float x1,
        float y1,
        in Matrix3x2 gridMatrix,
        in Matrix3x2 targetWorldToLocal)
    {
        EnsureOpaqueMaskCapacity(_opaqueMaskVertexCount + 6);

        var p0 = Vector2.Transform(Vector2.Transform(new Vector2(x0, y0), gridMatrix), targetWorldToLocal);
        var p1 = Vector2.Transform(Vector2.Transform(new Vector2(x1, y0), gridMatrix), targetWorldToLocal);
        var p2 = Vector2.Transform(Vector2.Transform(new Vector2(x1, y1), gridMatrix), targetWorldToLocal);
        var p3 = Vector2.Transform(Vector2.Transform(new Vector2(x0, y1), gridMatrix), targetWorldToLocal);

        var v0 = new DrawVertexUV2DColor(p0, Vector2.Zero, Color.Black);
        var v1 = new DrawVertexUV2DColor(p1, Vector2.Zero, Color.Black);
        var v2 = new DrawVertexUV2DColor(p2, Vector2.Zero, Color.Black);
        var v3 = new DrawVertexUV2DColor(p3, Vector2.Zero, Color.Black);

        _opaqueMaskVertices[_opaqueMaskVertexCount++] = v0;
        _opaqueMaskVertices[_opaqueMaskVertexCount++] = v1;
        _opaqueMaskVertices[_opaqueMaskVertexCount++] = v2;
        _opaqueMaskVertices[_opaqueMaskVertexCount++] = v0;
        _opaqueMaskVertices[_opaqueMaskVertexCount++] = v2;
        _opaqueMaskVertices[_opaqueMaskVertexCount++] = v3;
    }

    private void EnsureOpaqueMaskCapacity(int required)
    {
        if (_opaqueMaskVertices.Length >= required)
            return;

        var newLen = Math.Max(required, _opaqueMaskVertices.Length * 2);
        Array.Resize(ref _opaqueMaskVertices, newLen);
    }

    private void CollectOpenTileQuadsForUpwardTransmission(
        MapId currentMapId,
        in Box2Rotated worldBounds,
        in Box2 worldAabb,
        in Matrix3x2 targetWorldToLocal,
        in Matrix3x2 sourceWorldToLocal,
        Vector2i sourceLightSize)
    {
        _gridsScratch.Clear();
        _mapSystem.FindGridsIntersecting(currentMapId, worldAabb, ref _gridsScratch, approx: true);

        if (_gridsScratch.Count == 0)
            return;

        _intermediateCachesScratch.Clear();
        for (var g = 0; g < _gridsScratch.Count; g++)
        {
            var grid = _gridsScratch[g];
            var tileSize = grid.Comp.TileSize;
            if (tileSize <= 0f)
                continue;

            var cache = _openingCache.EnsureCache(grid.Owner, grid.Comp);
            EmitOpenTileQuadsForGrid(
                grid.Owner,
                cache,
                _intermediateCachesScratch,
                tileSize,
                worldBounds,
                includeUnallocatedChunks: false,
                targetWorldToLocal,
                sourceWorldToLocal,
                sourceLightSize);
        }

        _gridsScratch.Clear();
    }

    private void EmitOpenTileQuadsForGrid(
        EntityUid gridUid,
        ZOpeningCacheComponent primaryCache,
        List<ZOpeningCacheComponent> intersectCaches,
        float tileSize,
        in Box2Rotated worldBounds,
        bool includeUnallocatedChunks,
        in Matrix3x2 targetWorldToLocal,
        in Matrix3x2 sourceWorldToLocal,
        Vector2i sourceLightSize)
    {
        var (_, _, gridMatrix, gridInvMatrix) = _xformSystem.GetWorldPositionRotationMatrixWithInv(gridUid);
        var localBounds = gridInvMatrix.TransformBox(worldBounds);

        var minTileX = (int) MathF.Floor(localBounds.Left / tileSize);
        var minTileY = (int) MathF.Floor(localBounds.Bottom / tileSize);
        var maxTileX = (int) MathF.Floor(localBounds.Right / tileSize);
        var maxTileY = (int) MathF.Floor(localBounds.Top / tileSize);

        if (!includeUnallocatedChunks && primaryCache.HasAnyTiles)
        {
            var gBounds = primaryCache.GridTileBounds;
            minTileX = Math.Max(minTileX, gBounds.Left - 1);
            minTileY = Math.Max(minTileY, gBounds.Bottom - 1);
            maxTileX = Math.Min(maxTileX, gBounds.Right);
            maxTileY = Math.Min(maxTileY, gBounds.Top);
            if (minTileX > maxTileX || minTileY > maxTileY)
                return;
        }

        var chunkEnum = primaryCache.EnumerateChunksInTileRange(minTileX, minTileY, maxTileX, maxTileY, includeMissingChunks: includeUnallocatedChunks);
        while (chunkEnum.MoveNext(out var slice))
        {
            var openMask = slice.Exists ? slice.Chunk.OpenTileMask : ulong.MaxValue;
            if (openMask == 0UL)
                continue;

            for (var c = 0; c < intersectCaches.Count; c++)
            {
                if (intersectCaches[c].Chunks.TryGetValue(slice.ChunkCoords, out var midChunk))
                {
                    openMask &= midChunk.OpenTileMask;
                    if (openMask == 0UL)
                        break;
                }
            }

            if (openMask == 0UL)
                continue;

            if (openMask == ulong.MaxValue)
            {
                var x0 = (slice.ChunkBaseX + slice.Lx0) * tileSize;
                var y0 = (slice.ChunkBaseY + slice.Ly0) * tileSize;
                var x1 = (slice.ChunkBaseX + slice.Lx1 + 1) * tileSize;
                var y1 = (slice.ChunkBaseY + slice.Ly1 + 1) * tileSize;
                EmitLocalRectQuad(x0, y0, x1, y1, gridMatrix, targetWorldToLocal, sourceWorldToLocal, sourceLightSize);
                continue;
            }

            for (var ly = slice.Ly0; ly <= slice.Ly1; ly++)
            {
                var rowBits = ZOpeningChunk.GetRowBits(openMask, ly, slice.Lx0, slice.Lx1);
                if (rowBits == 0u)
                    continue;

                var y0 = (slice.ChunkBaseY + ly) * tileSize;
                var y1 = y0 + tileSize;

                var x = slice.Lx0;
                while (x <= slice.Lx1)
                {
                    if ((rowBits & (1u << x)) == 0u)
                    {
                        x++;
                        continue;
                    }

                    var runStart = x;
                    while (x <= slice.Lx1 && (rowBits & (1u << x)) != 0u)
                        x++;

                    var x0 = (slice.ChunkBaseX + runStart) * tileSize;
                    var x1 = (slice.ChunkBaseX + x) * tileSize;
                    EmitLocalRectQuad(x0, y0, x1, y1, gridMatrix, targetWorldToLocal, sourceWorldToLocal, sourceLightSize);
                }
            }
        }
    }

    private bool DrawOverheadPointLightsFromMapAbove(
        in OverlayDrawArgs args,
        CachedResources res,
        Vector2i lightSize,
        MapId mapAboveId,
        in Box2Rotated expandedWorldBounds,
        in Box2 expandedWorldAabb,
        in Matrix3x2 targetWorldToLocal,
        bool hasUpwardLight,
        out bool separatedUpwardTarget)
    {
        separatedUpwardTarget = false;
        if (!_lightTree.IsAvailable)
            return false;

        _gridsScratch.Clear();
        _mapSystem.FindGridsIntersecting(args.MapId, expandedWorldAabb, ref _gridsScratch, approx: true);
        if (_gridsScratch.Count == 0)
            return false;

        var wroteAny = false;
        var clearedTarget = false;

        for (var g = 0; g < _gridsScratch.Count; g++)
        {
            var curGrid = _gridsScratch[g];
            var tileSize = curGrid.Comp.TileSize;
            if (tileSize <= 0f)
                continue;

            if (!_deckQuery.TryComp(curGrid.Owner, out var deck) ||
                deck.GridAbove is not { } aboveGridUid ||
                !_gridQuery.TryComp(aboveGridUid, out var aboveGrid))
            {
                continue;
            }

            var curCache = _openingCache.EnsureCache(curGrid.Owner, curGrid.Comp);
            if (!curCache.HasAnyTiles || curCache.Chunks.Count == 0)
                continue;

            var aboveCache = _openingCache.EnsureCache(aboveGridUid, aboveGrid);
            var (_, _, gridMatrix, gridInvMatrix) = _xformSystem.GetWorldPositionRotationMatrixWithInv(curGrid.Owner);
            var localBounds = gridInvMatrix.TransformBox(expandedWorldBounds);

            // Collect exact tiles on curGrid that have non-empty floor/walls under an open/transparent tile on GridAbove
            _overheadOpenTilesScratch.Clear();
            var openMinX = int.MaxValue;
            var openMinY = int.MaxValue;
            var openMaxX = int.MinValue;
            var openMaxY = int.MinValue;

            var chunkEnum = curCache.EnumerateChunksInLocalBounds(localBounds, tileSize, clampToGridBounds: true, includeMissingChunks: false);
            while (chunkEnum.MoveNext(out var slice))
            {
                if (slice.Chunk.NonEmptyMask == 0UL)
                    continue;

                var aboveOpenMask = aboveCache.Chunks.TryGetValue(slice.ChunkCoords, out var aboveChunk)
                    ? aboveChunk.OpenTileMask
                    : ulong.MaxValue;

                var openAboveMask = slice.Chunk.NonEmptyMask & aboveOpenMask;
                if (openAboveMask == 0UL)
                    continue;

                for (var ly = slice.Ly0; ly <= slice.Ly1; ly++)
                {
                    var rowBits = ZOpeningChunk.GetRowBits(openAboveMask, ly, slice.Lx0, slice.Lx1);
                    if (rowBits == 0u)
                        continue;

                    var ty = slice.ChunkBaseY + ly;
                    for (var lx = slice.Lx0; lx <= slice.Lx1; lx++)
                    {
                        if ((rowBits & (1u << lx)) == 0u)
                            continue;

                        var tx = slice.ChunkBaseX + lx;
                        _overheadOpenTilesScratch.Add(new Vector2i(tx, ty));
                        if (tx < openMinX) openMinX = tx;
                        if (ty < openMinY) openMinY = ty;
                        if (tx > openMaxX) openMaxX = tx;
                        if (ty > openMaxY) openMaxY = ty;
                    }
                }
            }

            if (_overheadOpenTilesScratch.Count == 0)
                continue;

            var openLocalBox = new Box2(
                openMinX * tileSize,
                openMinY * tileSize,
                (openMaxX + 1) * tileSize,
                (openMaxY + 1) * tileSize);
            var openWorldBox = TransformBox(openLocalBox, gridMatrix);
            var lightQueryBox = openWorldBox.Enlarged(_maxLightRadius);

            _overheadLightsScratch.Clear();
            var queryState = new OverheadLightQueryState(
                _xformSystem,
                _xformQuery,
                openWorldBox,
                _overheadLightsScratch);

            _lightTree.QueryAabb(
                ref queryState,
                static (ref OverheadLightQueryState state, in ComponentTreeEntry<SharedPointLightComponent> entry) =>
                {
                    if (state.Lights.Count >= MaxOverheadLights)
                        return false;

                    var light = entry.Component;
                    if (!light.Enabled || light.ContainerOccluded || light.Radius <= 0.1f || light.Energy <= 0.001f)
                        return true;

                    var (pos, rot) = state.XformSys.GetWorldPositionRotation(entry.Transform, state.XformQuery);
                    pos += rot.RotateVec(light.Offset);

                    if (!new Circle(pos, light.Radius).Intersects(state.OpenWorldBox))
                        return true;

                    state.Lights.Add(new OverheadLightEntry(
                        pos,
                        light.Color,
                        light.Radius,
                        light.Energy,
                        light.Falloff,
                        light.CurveFactor,
                        light.CastShadows));
                    return true;
                },
                mapAboveId,
                lightQueryBox,
                approx: true);

            if (_overheadLightsScratch.Count == 0)
                continue;

            var aboveInvMatrix = _xformSystem.GetInvWorldMatrix(aboveGridUid);

            // Build all qualifying lights' vertex slices into one contiguous buffer first, then submit all
            // overhead lights inside a SINGLE RenderInRenderTarget pass (1 FBO switch instead of up to 24).
            _quadVertexCount = 0;
            _overheadBatchesScratch.Clear();

            for (var l = 0; l < _overheadLightsScratch.Count; l++)
            {
                var light = _overheadLightsScratch[l];
                var lightLocal = Vector2.Transform(light.Position, aboveInvMatrix);
                var lightTile = new Vector2i(
                    (int) MathF.Floor(lightLocal.X / tileSize),
                    (int) MathF.Floor(lightLocal.Y / tileSize));
                var radiusPlusTileSq = (light.Radius + tileSize) * (light.Radius + tileSize);

                var batchStart = _quadVertexCount;

                for (var t = 0; t < _overheadOpenTilesScratch.Count; t++)
                {
                    var tile = _overheadOpenTilesScratch[t];
                    var tileCenterLocal = new Vector2((tile.X + 0.5f) * tileSize, (tile.Y + 0.5f) * tileSize);
                    var tileCenterWorld = Vector2.Transform(tileCenterLocal, gridMatrix);
                    if (Vector2.DistanceSquared(tileCenterWorld, light.Position) > radiusPlusTileSq)
                        continue;

                    // Tile-LOS occlusion on MapAbove so lights behind solid walls on Deck +1 cannot leak through openings
                    if (light.CastShadows && !IsTileVisibleOnCache(aboveCache, lightTile, tile))
                        continue;

                    var x0 = tile.X * tileSize;
                    var y0 = tile.Y * tileSize;
                    var x1 = x0 + tileSize;
                    var y1 = y0 + tileSize;

                    var w0 = Vector2.Transform(new Vector2(x0, y0), gridMatrix);
                    var w1 = Vector2.Transform(new Vector2(x1, y0), gridMatrix);
                    var w2 = Vector2.Transform(new Vector2(x1, y1), gridMatrix);
                    var w3 = Vector2.Transform(new Vector2(x0, y1), gridMatrix);

                    EmitWorldPositionUvQuad(w0, w1, w2, w3, targetWorldToLocal);
                }

                var batchCount = _quadVertexCount - batchStart;
                if (batchCount > 0)
                    _overheadBatchesScratch.Add((l, batchStart, batchCount));
            }

            if (_overheadBatchesScratch.Count == 0)
                continue;

            EnsureScratchTargets(res, lightSize);
            var screen = args.RenderHandle.DrawingHandleScreen;

            // Preserve upward-transmitted light in UpwardOnlyTarget (blurred once) before overwriting
            // TransmittedTarget with Deck +1 overhead point lights so Deck -1 never subtracts Deck +1's lights.
            if (hasUpwardLight && !separatedUpwardTarget)
            {
                _clyde.BlurRenderTarget(args.Viewport, res.TransmittedTarget!, res.BlurTarget!, args.Viewport.Eye!, SpreadBlurMultiplier);
                EnsureUpwardOnlyTarget(res, lightSize);
                _copyShader ??= _proto.Index(CopyShaderId).Instance();
                var copyShader = _copyShader;
                var fullLightRect = UIBox2.FromDimensions(Vector2.Zero, lightSize);
                args.WorldHandle.RenderInRenderTarget(res.UpwardOnlyTarget!, () =>
                {
                    screen.UseShader(copyShader);
                    screen.DrawTextureRect(res.TransmittedTarget!.Texture, fullLightRect);
                    screen.UseShader(null);
                }, clearColor: null);

                separatedUpwardTarget = true;
                clearedTarget = false;
            }

            Color? clearCol = clearedTarget ? null : Color.Black;
            clearedTarget = true;

            // Clyde defers DrawPrimitives commands until RenderInRenderTarget flushes at callback exit,
            // storing only the ShaderInstance handle per batch. Use a distinct pooled ShaderInstance per
            // overhead light so earlier batches' uniforms are never overwritten by later lights in the loop.
            var pointShaderProto = _proto.Index(TransmitPointShaderId);
            args.WorldHandle.RenderInRenderTarget(res.TransmittedTarget!, () =>
            {
                for (var b = 0; b < _overheadBatchesScratch.Count && b < _transmitPointShaders.Length; b++)
                {
                    var (lightIdx, vertOffset, vertCount) = _overheadBatchesScratch[b];
                    var light = _overheadLightsScratch[lightIdx];
                    var linearColor = Color.FromSrgb(light.Color);
                    var pointShader = _transmitPointShaders[b] ??= pointShaderProto.InstanceUnique();
                    pointShader.SetParameter("lightColor", new Vector3(linearColor.R, linearColor.G, linearColor.B));
                    pointShader.SetParameter("lightCenter", light.Position);
                    pointShader.SetParameter("lightRange", light.Radius);
                    pointShader.SetParameter("lightPower", light.Energy * OverheadPointTransmitFactor);
                    pointShader.SetParameter("lightFalloff", light.Falloff);
                    pointShader.SetParameter("lightCurveFactor", light.CurveFactor);
                    pointShader.SetParameter("verticalHeightSq", OverheadVerticalHeightSq);

                    screen.UseShader(pointShader);
                    screen.DrawPrimitives(
                        DrawPrimitiveTopology.TriangleList,
                        Texture.White,
                        _quadVertices.AsSpan(vertOffset, vertCount));
                }

                screen.UseShader(null);
            }, clearColor: clearCol);

            wroteAny = true;
        }

        _gridsScratch.Clear();
        _overheadLightsScratch.Clear();
        _overheadOpenTilesScratch.Clear();
        _overheadBatchesScratch.Clear();
        return wroteAny;
    }

    private void EmitLocalRectQuad(
        float x0,
        float y0,
        float x1,
        float y1,
        in Matrix3x2 gridMatrix,
        in Matrix3x2 targetWorldToLocal,
        in Matrix3x2 sourceWorldToLocal,
        Vector2i sourceLightSize)
    {
        var w0 = Vector2.Transform(new Vector2(x0, y0), gridMatrix);
        var w1 = Vector2.Transform(new Vector2(x1, y0), gridMatrix);
        var w2 = Vector2.Transform(new Vector2(x1, y1), gridMatrix);
        var w3 = Vector2.Transform(new Vector2(x0, y1), gridMatrix);

        EmitWorldQuad(w0, w1, w2, w3, targetWorldToLocal, sourceWorldToLocal, sourceLightSize);
    }

    private void EmitWorldQuad(
        Vector2 w0,
        Vector2 w1,
        Vector2 w2,
        Vector2 w3,
        in Matrix3x2 targetWorldToLocal,
        in Matrix3x2 sourceWorldToLocal,
        Vector2i sourceLightSize)
    {
        EnsureQuadCapacity(_quadVertexCount + 6);

        var p0 = Vector2.Transform(w0, targetWorldToLocal);
        var p1 = Vector2.Transform(w1, targetWorldToLocal);
        var p2 = Vector2.Transform(w2, targetWorldToLocal);
        var p3 = Vector2.Transform(w3, targetWorldToLocal);

        var invW = 1f / sourceLightSize.X;
        var invH = 1f / sourceLightSize.Y;

        var u0 = WorldToSourceGlUv(w0, sourceWorldToLocal, invW, invH);
        var u1 = WorldToSourceGlUv(w1, sourceWorldToLocal, invW, invH);
        var u2 = WorldToSourceGlUv(w2, sourceWorldToLocal, invW, invH);
        var u3 = WorldToSourceGlUv(w3, sourceWorldToLocal, invW, invH);

        var v0 = new DrawVertexUV2DColor(p0, u0, Color.White);
        var v1 = new DrawVertexUV2DColor(p1, u1, Color.White);
        var v2 = new DrawVertexUV2DColor(p2, u2, Color.White);
        var v3 = new DrawVertexUV2DColor(p3, u3, Color.White);

        _quadVertices[_quadVertexCount++] = v0;
        _quadVertices[_quadVertexCount++] = v1;
        _quadVertices[_quadVertexCount++] = v2;
        _quadVertices[_quadVertexCount++] = v0;
        _quadVertices[_quadVertexCount++] = v2;
        _quadVertices[_quadVertexCount++] = v3;
    }

    private void EmitWorldPositionUvQuad(
        Vector2 w0,
        Vector2 w1,
        Vector2 w2,
        Vector2 w3,
        in Matrix3x2 targetWorldToLocal)
    {
        EnsureQuadCapacity(_quadVertexCount + 6);

        var p0 = Vector2.Transform(w0, targetWorldToLocal);
        var p1 = Vector2.Transform(w1, targetWorldToLocal);
        var p2 = Vector2.Transform(w2, targetWorldToLocal);
        var p3 = Vector2.Transform(w3, targetWorldToLocal);

        var v0 = new DrawVertexUV2DColor(p0, w0, Color.White);
        var v1 = new DrawVertexUV2DColor(p1, w1, Color.White);
        var v2 = new DrawVertexUV2DColor(p2, w2, Color.White);
        var v3 = new DrawVertexUV2DColor(p3, w3, Color.White);

        _quadVertices[_quadVertexCount++] = v0;
        _quadVertices[_quadVertexCount++] = v1;
        _quadVertices[_quadVertexCount++] = v2;
        _quadVertices[_quadVertexCount++] = v0;
        _quadVertices[_quadVertexCount++] = v2;
        _quadVertices[_quadVertexCount++] = v3;
    }

    private void EnsureQuadCapacity(int required)
    {
        if (_quadVertices.Length >= required)
            return;

        var newLen = Math.Max(required, _quadVertices.Length * 2);
        Array.Resize(ref _quadVertices, newLen);
    }

    private static Vector2 WorldToSourceGlUv(Vector2 worldPos, in Matrix3x2 sourceWorldToLocal, float invW, float invH)
    {
        var local = Vector2.Transform(worldPos, sourceWorldToLocal);
        return new Vector2(local.X * invW, 1f - local.Y * invH);
    }

    private static Box2 TransformBox(in Box2 box, in Matrix3x2 matrix)
    {
        var c0 = Vector2.Transform(box.BottomLeft, matrix);
        var c1 = Vector2.Transform(box.BottomRight, matrix);
        var c2 = Vector2.Transform(box.TopLeft, matrix);
        var c3 = Vector2.Transform(box.TopRight, matrix);

        var minX = MathF.Min(MathF.Min(c0.X, c1.X), MathF.Min(c2.X, c3.X));
        var minY = MathF.Min(MathF.Min(c0.Y, c1.Y), MathF.Min(c2.Y, c3.Y));
        var maxX = MathF.Max(MathF.Max(c0.X, c1.X), MathF.Max(c2.X, c3.X));
        var maxY = MathF.Max(MathF.Max(c0.Y, c1.Y), MathF.Max(c2.Y, c3.Y));
        return new Box2(minX, minY, maxX, maxY);
    }

    private static bool IsTileVisibleOnCache(ZOpeningCacheComponent cache, Vector2i fromTile, Vector2i toTile)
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
                ZOpeningCacheSystem.IsTileOccluded(cache, new Vector2i(x0, y0)))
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

    private readonly record struct OverheadLightEntry(
        Vector2 Position,
        Color Color,
        float Radius,
        float Energy,
        float Falloff,
        float CurveFactor,
        bool CastShadows);

    private struct OverheadLightQueryState(
        SharedTransformSystem xformSys,
        EntityQuery<TransformComponent> xformQuery,
        Box2 openWorldBox,
        List<OverheadLightEntry> lights)
    {
        public readonly SharedTransformSystem XformSys = xformSys;
        public readonly EntityQuery<TransformComponent> XformQuery = xformQuery;
        public readonly Box2 OpenWorldBox = openWorldBox;
        public readonly List<OverheadLightEntry> Lights = lights;
    }

    private sealed class CachedResources : IDisposable
    {
        public IRenderTexture? TransmittedTarget;
        public IRenderTexture? UpwardOnlyTarget;
        public IRenderTexture? BlurTarget;
        public bool HasTransmittedThisFrame;
        public bool HasUpwardTransmittedThisFrame;
        public bool UseUpwardOnlyTarget;
        public MapId LastRenderedMapId;

        public void Dispose()
        {
            TransmittedTarget?.Dispose();
            UpwardOnlyTarget?.Dispose();
            BlurTarget?.Dispose();
        }
    }
}
