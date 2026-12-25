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
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;
using Robust.Shared.Prototypes;

namespace Content.Client.Viewport;

public sealed partial class ScalingViewport
{
    private const string ZDeckCompositeShaderId = "ZDeckComposite";

    private IClydeViewport? _zScratchViewport;
    private IClydeViewport? _zUpperScratchViewport;
    private ShaderInstance? _zDeckCompositeShader;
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

        _zUpperScratchViewport?.Dispose();
        _zUpperScratchViewport = null;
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
            _zScratchViewport.RenderScale = _viewport.RenderScale;
            _zScratchViewport.ClearColor = new Color(0f, 0f, 0f, 0f);
        }

        return _zScratchViewport;
    }

    private IClydeViewport EnsureZUpperScratchViewport()
    {
        var desiredSize = _viewport!.Size;
        if (_zUpperScratchViewport != null && _zUpperScratchViewport.Size != desiredSize)
        {
            _zUpperScratchViewport.Dispose();
            _zUpperScratchViewport = null;
        }

        if (_zUpperScratchViewport == null)
        {
            _zUpperScratchViewport = _clyde.CreateViewport(
                desiredSize,
                new TextureSampleParameters
                {
                    Filter = StretchMode == ScalingViewportStretchMode.Bilinear,
                });
            _zUpperScratchViewport.RenderScale = _viewport.RenderScale;
            _zUpperScratchViewport.ClearColor = new Color(0f, 0f, 0f, 0f);
        }

        return _zUpperScratchViewport;
    }

    private void RenderViewportWithZLevels(IRenderHandle handle)
    {
        if (_viewport == null)
            return;

        if (_eye == null || _eye.Position.MapId == MapId.Nullspace || _zMaxBelowRender <= 0)
        {
            _viewport.Render();
            return;
        }

        var mapSys = _entityManager.System<SharedMapSystem>();
        var currentMapUid = mapSys.GetMapOrInvalid(_eye.Position.MapId);
        if (!currentMapUid.IsValid() || !_entityManager.TryGetComponent<ZMapComponent>(currentMapUid, out var currentZMap))
        {
            _viewport.Render();
            return;
        }

        var zLevels = _entityManager.System<SharedZLevelsSystem>();
        var openingCache = _entityManager.System<ZOpeningCacheSystem>();
        var xformSys = _entityManager.System<SharedTransformSystem>();

        // Collect visible lower decks via ZOpeningCache fast-path & recursive cascade
        _visibleLowerDecks.Clear();
        var worldBounds = ComputeViewportWorldBox(_eye, _viewport);

        if (currentZMap.MapBelow != null &&
            HasAnyDownwardOpeningInView(mapSys, openingCache, xformSys, _eye.Position.MapId, worldBounds))
        {
            var probeMapUid = currentMapUid;
            var probeDepth = currentZMap.Depth;
            for (var step = 1; step <= _zMaxBelowRender; step++)
            {
                if (!zLevels.TryGetMapOffset(probeMapUid, -1, out var lowerMapUid) ||
                    !_entityManager.TryGetComponent<MapComponent>(lowerMapUid, out var lowerMapComp))
                {
                    break;
                }

                var lowerDepth = probeDepth - 1;
                _visibleLowerDecks.Add((lowerMapUid, lowerMapComp.MapId, lowerDepth));

                // If this lower deck completely covers the viewport with opaque tiles, stop cascading further down!
                if (!HasAnyDownwardOpeningInView(mapSys, openingCache, xformSys, lowerMapComp.MapId, worldBounds))
                    break;

                probeMapUid = lowerMapUid;
                probeDepth = lowerDepth;
            }
        }

        // Fast-path early-out: zero lower decks visible -> vanilla single pass with 0 extra GPU cost!
        if (_visibleLowerDecks.Count == 0)
        {
            _viewport.Eye = _eye;
            _viewport.ClearColor = Color.Black;
            _viewport.Render();
            RenderUpperStairPortals(handle, currentMapUid, _viewport.FovRenderTarget);
            return;
        }

        // Multi-pass painter's algorithm: bottom-most deck (-K) -> ... -> Deck -1 -> Deck 0
        // Stacked blackening: each lower deck receives one Color(0, 0, 0, alpha) pass before the next deck composites over it,
        // giving exact exponential darkening I_final(-n) = I_lit(-n) * (1 - alpha)^n.
        var scratch = EnsureZScratchViewport();
        _zDeckCompositeShader ??= _prototypeManager.Index<ShaderPrototype>(ZDeckCompositeShaderId).Instance();

        var fullRect = UIBox2.FromDimensions(Vector2.Zero, _viewport.Size);
        var darkenColor = new Color(0f, 0f, 0f, _zDarkenAlpha);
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

            // Apply 1st stacked blackening pass
            handle.RenderInRenderTarget(_viewport.RenderTarget, () =>
            {
                handle.DrawingHandleScreen.DrawRect(fullRect, darkenColor);
            }, clearColor: null);

            // Intermediate lower decks: (-K+1) up to (-1)
            for (var i = bottomIndex - 1; i >= 0; i--)
            {
                var deck = _visibleLowerDecks[i];
                _zAuxEye.CopyAlignedFrom(savedEye, deck.MapId, deck.Depth, isPrimary: false, drawParallax: false);

                scratch.ClearColor = new Color(0f, 0f, 0f, 0f);
                scratch.Eye = _zAuxEye;
                scratch.Render();

                handle.RenderInRenderTarget(_viewport.RenderTarget, () =>
                {
                    handle.DrawingHandleScreen.UseShader(_zDeckCompositeShader);
                    handle.DrawingHandleScreen.DrawTextureRect(scratch.RenderTarget.Texture, fullRect);
                    handle.DrawingHandleScreen.UseShader(null);
                    handle.DrawingHandleScreen.DrawRect(fullRect, darkenColor);
                }, clearColor: null);
            }

            // Final pass: Player's current Deck 0 rendered onto transparent scratch target using savedEye directly
            // (preserves args.Viewport.Eye == eyeComp.Eye for DamageOverlay and preserves scratch.FovRenderTarget for Phase 7!)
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

        // Phase 7 hook: composite upward stair portals using Deck 0's preserved scratch.FovRenderTarget
        RenderUpperStairPortals(handle, currentMapUid, scratch.FovRenderTarget);
    }

    /// <summary>
    /// Hook implemented in Phase 7 for visually continuous upward stair portal insets.
    /// </summary>
    partial void RenderUpperStairPortals(IRenderHandle handle, EntityUid currentMapUid, IRenderTexture deckZeroFovTarget);

    private static Box2 ComputeViewportWorldBox(IEye eye, IClydeViewport viewport)
    {
        var halfSizeMeters = ((Vector2) viewport.Size / (viewport.RenderScale * EyeManager.PixelsPerMeter)) * eye.Zoom * 0.5f;
        var center = eye.Position.Position;
        var rot = eye.Rotation;
        var absCos = MathF.Abs(MathF.Cos((float) rot.Theta));
        var absSin = MathF.Abs(MathF.Sin((float) rot.Theta));
        var extX = halfSizeMeters.X * absCos + halfSizeMeters.Y * absSin + 1f;
        var extY = halfSizeMeters.X * absSin + halfSizeMeters.Y * absCos + 1f;
        return new Box2(center.X - extX, center.Y - extY, center.X + extX, center.Y + extY);
    }

    private bool HasAnyDownwardOpeningInView(
        SharedMapSystem mapSys,
        ZOpeningCacheSystem openingCache,
        SharedTransformSystem xformSys,
        MapId mapId,
        Box2 worldBox)
    {
        // Fast check: if viewer center sits on a grid that fully covers the viewport with zero open tiles, return false!
        if (!mapSys.TryFindGridAt(mapId, worldBox.Center, out var gridUid, out _))
            return true;

        var invMatrix = xformSys.GetInvWorldMatrix(gridUid);
        var c0 = Vector2.Transform(worldBox.BottomLeft, invMatrix);
        var c1 = Vector2.Transform(worldBox.BottomRight, invMatrix);
        var c2 = Vector2.Transform(worldBox.TopLeft, invMatrix);
        var c3 = Vector2.Transform(worldBox.TopRight, invMatrix);

        var minX = MathF.Min(MathF.Min(c0.X, c1.X), MathF.Min(c2.X, c3.X));
        var minY = MathF.Min(MathF.Min(c0.Y, c1.Y), MathF.Min(c2.Y, c3.Y));
        var maxX = MathF.Max(MathF.Max(c0.X, c1.X), MathF.Max(c2.X, c3.X));
        var maxY = MathF.Max(MathF.Max(c0.Y, c1.Y), MathF.Max(c2.Y, c3.Y));

        return openingCache.HasAnyOpeningInLocalBounds(gridUid, new Box2(minX, minY, maxX, maxY));
    }
}
