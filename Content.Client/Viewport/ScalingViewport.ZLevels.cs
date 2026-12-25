using System;
using System.Collections.Generic;
using System.Numerics;
using Content.Client._Oxyd.ZLevels.Rendering;
using Content.Shared._Oxyd;
using Content.Shared._Oxyd.ZLevels.Components;
using Content.Shared._Oxyd.ZLevels.Systems;
using Robust.Client.Graphics;
using Robust.Shared.Graphics;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Robust.Shared.Prototypes;

namespace Content.Client.Viewport;

public sealed partial class ScalingViewport
{
    private const string ZDeckCompositeShaderId = "ZDeckComposite";

    private IClydeViewport? _zScratchViewport;
    private ShaderInstance? _zDeckCompositeShader;
    private SharedMapSystem? _zMapSys;
    private SharedZLevelsSystem? _zLevelsSys;
    private ZOpeningCacheSystem? _zOpeningCacheSys;
    private SharedTransformSystem? _zTransformSys;
    private readonly OxydZEye _zAuxEye = new();
    private readonly List<(EntityUid MapUid, MapId MapId, int Depth)> _visibleLowerDecks = new();

    private float _zDarkenAlpha = OxydCvars.ZDarkenAlphaPerLevel.DefaultValue;
    private int _zMaxBelowRender = OxydCvars.ZMaxBelowRender.DefaultValue;

    private void InitializeZLevels()
    {
        _cfg.OnValueChanged(OxydCvars.ZDarkenAlphaPerLevel, v => _zDarkenAlpha = Math.Clamp(v, 0.05f, 0.70f), true);
        _cfg.OnValueChanged(OxydCvars.ZMaxBelowRender, v => _zMaxBelowRender = Math.Clamp(v, 0, 10), true);
    }

    private void DisposeZLevelViewports()
    {
        _zScratchViewport?.Dispose();
        _zScratchViewport = null;

        _zMapSys = null;
        _zLevelsSys = null;
        _zOpeningCacheSys = null;
        _zTransformSys = null;

        DisposeZStairResources();
    }

    private IClydeViewport EnsureZScratchViewport()
    {
        var desiredSize = _viewport!.Size;
        if (_zScratchViewport != null && _zScratchViewport.Size != desiredSize)
        {
            _zScratchViewport.Dispose();
            _zScratchViewport = null;
        }

        if (_zScratchViewport == null)
        {
            _zScratchViewport = _clyde.CreateViewport(
                desiredSize,
                new TextureSampleParameters
                {
                    Filter = StretchMode == ScalingViewportStretchMode.Bilinear,
                });
            _zScratchViewport.ClearColor = new Color(0f, 0f, 0f, 0f);
        }

        _zScratchViewport.RenderScale = _viewport.RenderScale;
        return _zScratchViewport;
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

        // Collect LOS-culled, cascade-pruned, non-empty visible lower decks via ZOpeningCacheSystem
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

        // Fast-path early-out: zero lower decks visible -> vanilla single pass with 0 extra GPU cost!
        if (_visibleLowerDecks.Count == 0)
        {
            _viewport.Eye = _eye;
            _viewport.ClearColor = Color.Black;
            _viewport.Render();
            RenderUpperStairPortals(handle, currentMapUid, worldBounds);
            return;
        }

        // Multi-pass painter's algorithm: bottom-most deck (-K) -> ... -> Deck -1 -> Deck 0
        // Stacked blackening uses exact depth deltas so skipped empty intermediate decks still preserve
        // exact exponential darkening I_final(-n) = I_lit(-n) * (1 - alpha)^n.
        var scratch = EnsureZScratchViewport();
        _zDeckCompositeShader ??= _prototypeManager.Index<ShaderPrototype>(ZDeckCompositeShaderId).Instance();

        var fullRect = UIBox2.FromDimensions(Vector2.Zero, _viewport.Size);
        var savedEye = _eye;

        try
        {
            // Pass 0: Render bottom-most visible deck (-K) directly into _viewport with parallax enabled
            var bottomIndex = _visibleLowerDecks.Count - 1;
            var bottom = _visibleLowerDecks[bottomIndex];
            _zAuxEye.CopyAlignedFrom(savedEye, bottom.MapId, bottom.Depth, isPrimary: false, drawParallax: true);

            _viewport.Eye = _zAuxEye;
            _viewport.ClearColor = Color.Black;
            _viewport.Render();

            // Apply stacked blackening for depth steps between bottom deck and next visible deck above it
            var bottomNextDepth = bottomIndex > 0 ? _visibleLowerDecks[bottomIndex - 1].Depth : currentZMap.Depth;
            var bottomDarkenColor = new Color(0f, 0f, 0f, ComputeStackedDarkenAlpha(bottomNextDepth - bottom.Depth));
            handle.RenderInRenderTarget(_viewport.RenderTarget, () =>
            {
                handle.DrawingHandleScreen.DrawRect(fullRect, bottomDarkenColor);
            }, clearColor: null);

            // Intermediate lower decks: (-K+1) up to (-1)
            for (var i = bottomIndex - 1; i >= 0; i--)
            {
                var deck = _visibleLowerDecks[i];
                _zAuxEye.CopyAlignedFrom(savedEye, deck.MapId, deck.Depth, isPrimary: false, drawParallax: false);

                scratch.ClearColor = new Color(0f, 0f, 0f, 0f);
                scratch.Eye = _zAuxEye;
                scratch.Render();

                var nextDepth = i > 0 ? _visibleLowerDecks[i - 1].Depth : currentZMap.Depth;
                var stepDarkenColor = new Color(0f, 0f, 0f, ComputeStackedDarkenAlpha(nextDepth - deck.Depth));

                handle.RenderInRenderTarget(_viewport.RenderTarget, () =>
                {
                    handle.DrawingHandleScreen.UseShader(_zDeckCompositeShader);
                    handle.DrawingHandleScreen.DrawTextureRect(scratch.RenderTarget.Texture, fullRect);
                    handle.DrawingHandleScreen.UseShader(null);
                    handle.DrawingHandleScreen.DrawRect(fullRect, stepDarkenColor);
                }, clearColor: null);
            }

            // Final pass: Player's current Deck 0 rendered onto transparent scratch target using savedEye directly
            // (preserves args.Viewport.Eye == eyeComp.Eye for DamageOverlay and screen-space overlays)
            scratch.ClearColor = new Color(0f, 0f, 0f, 0f);
            scratch.Eye = savedEye;
            ZLevelRenderContext.SuppressParallax = true;
            try
            {
                scratch.Render();
            }
            finally
            {
                ZLevelRenderContext.SuppressParallax = false;
            }

            // Composite Deck 0 over darkened lower stack (FOV outside walls has alpha=1, naturally masking lower decks!)
            handle.RenderInRenderTarget(_viewport.RenderTarget, () =>
            {
                handle.DrawingHandleScreen.UseShader(_zDeckCompositeShader);
                handle.DrawingHandleScreen.DrawTextureRect(scratch.RenderTarget.Texture, fullRect);
                handle.DrawingHandleScreen.UseShader(null);
            }, clearColor: null);
        }
        finally
        {
            _viewport.Eye = savedEye;
            _viewport.ClearColor = Color.Black;
        }

        // Phase 7 hook: composite upward stair portals (reuses _zScratchViewport after Deck 0 composite)
        RenderUpperStairPortals(handle, currentMapUid, worldBounds);
    }

    private float ComputeStackedDarkenAlpha(int depthSteps)
    {
        if (depthSteps <= 1)
            return _zDarkenAlpha;

        return 1f - MathF.Pow(1f - _zDarkenAlpha, depthSteps);
    }

    /// <summary>
    /// Hook implemented in Phase 7 for visually continuous upward stair portal insets.
    /// </summary>
    partial void RenderUpperStairPortals(IRenderHandle handle, EntityUid currentMapUid, Box2 worldBounds);

    partial void DisposeZStairResources();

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
