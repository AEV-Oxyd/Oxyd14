using System.Numerics;
using Content.Client._Oxyd.ZLevels.Rendering;
using Content.Client.Parallax.Managers;
using Content.Shared.CCVar;
using Content.Shared.Parallax.Biomes;
using Robust.Client.GameObjects;
using Robust.Client.Graphics;
using Robust.Shared.Configuration;
using Robust.Shared.Enums;
using Robust.Shared.Map;
using Robust.Shared.Prototypes;
using Robust.Shared.Timing;

namespace Content.Client.Parallax;

public sealed partial class ParallaxOverlay : Overlay
{
    [Dependency] private IEntityManager _entManager = default!;
    [Dependency] private IGameTiming _timing = default!;
    [Dependency] private IPrototypeManager _prototypeManager = default!;
    [Dependency] private IConfigurationManager _configurationManager = default!;
    [Dependency] private IParallaxManager _manager = default!;
    private readonly SharedMapSystem _mapSystem;
    private readonly ParallaxSystem _parallax;

    public override OverlaySpace Space => OverlaySpace.WorldSpaceBelowWorld;

    public ParallaxOverlay()
    {
        ZIndex = ParallaxSystem.ParallaxZIndex;
        IoCManager.InjectDependencies(this);
        _mapSystem = _entManager.System<SharedMapSystem>();
        _parallax = _entManager.System<ParallaxSystem>();
    }

    protected override bool BeforeDraw(in OverlayDrawArgs args)
    {
        if (ZLevelRenderContext.SuppressParallax || args.Viewport.Eye is OxydZEye { DrawParallax: false })
            return false;

        if (ZLevelRenderContext.ParallaxHoleRect != null)
        {
            return CanDrawForMap(
                ZLevelRenderContext.ParallaxOverrideMapUid,
                ZLevelRenderContext.ParallaxOverrideMapId);
        }

        if (args.MapId == MapId.Nullspace || _entManager.HasComponent<BiomeComponent>(_mapSystem.GetMapOrInvalid(args.MapId)))
            return false;

        return true;
    }

    public bool CanDrawForMap(EntityUid mapUid, MapId mapId)
    {
        if (mapId == MapId.Nullspace || !_configurationManager.GetCVar(CCVars.ParallaxEnabled))
            return false;

        if (mapUid.IsValid() && _entManager.HasComponent<BiomeComponent>(mapUid))
            return false;

        return true;
    }

    protected override void Draw(in OverlayDrawArgs args)
    {
        if (args.MapId == MapId.Nullspace)
            return;

        if (!_configurationManager.GetCVar(CCVars.ParallaxEnabled))
            return;

        var position = args.Viewport.Eye?.Position.Position ?? Vector2.Zero;

        if (ZLevelRenderContext.ParallaxHoleRect is { } hole)
        {
            var mapId = ZLevelRenderContext.ParallaxOverrideMapId;
            if (mapId == MapId.Nullspace)
                return;

            var vpSize = args.Viewport.Size;
            var left = Math.Clamp(hole.Left, 0, vpSize.X);
            var top = Math.Clamp(hole.Top, 0, vpSize.Y);
            var right = Math.Clamp(hole.Right, left, vpSize.X);
            var bottom = Math.Clamp(hole.Bottom, top, vpSize.Y);

            var handle = args.RenderHandle;
            var world = args.WorldHandle;

            // Fill only the up-to-4 disjoint border strips outside the lower-deck composite box with
            // opaque black + space parallax, keeping `hole` at alpha=0 so Deck 0 openings remain transparent.
            if (top > 0)
            {
                handle.SetScissor(new UIBox2i(0, 0, vpSize.X, top));
                world.UseShader(null);
                world.DrawRect(args.WorldAABB, Color.Black);
                DrawBackground(world, mapId, position, args.WorldAABB);
            }

            if (bottom < vpSize.Y)
            {
                handle.SetScissor(new UIBox2i(0, bottom, vpSize.X, vpSize.Y));
                world.UseShader(null);
                world.DrawRect(args.WorldAABB, Color.Black);
                DrawBackground(world, mapId, position, args.WorldAABB);
            }

            if (left > 0 && bottom > top)
            {
                handle.SetScissor(new UIBox2i(0, top, left, bottom));
                world.UseShader(null);
                world.DrawRect(args.WorldAABB, Color.Black);
                DrawBackground(world, mapId, position, args.WorldAABB);
            }

            if (right < vpSize.X && bottom > top)
            {
                handle.SetScissor(new UIBox2i(right, top, vpSize.X, bottom));
                world.UseShader(null);
                world.DrawRect(args.WorldAABB, Color.Black);
                DrawBackground(world, mapId, position, args.WorldAABB);
            }

            world.UseShader(null);
            handle.SetScissor(null);
            return;
        }

        DrawBackground(args.WorldHandle, args.MapId, position, args.WorldAABB);
    }

    /// <summary>
    /// Draws space parallax layers for <paramref name="mapId"/> using <paramref name="worldHandle"/>.
    /// Used both by the normal world-space overlay pass and by multi-Z compositing to draw unshaded
    /// background space behind darkened lower decks.
    /// </summary>
    public void DrawBackground(DrawingHandleWorld worldHandle, MapId mapId, Vector2 eyePosition, Box2 worldAabb)
    {
        if (mapId == MapId.Nullspace || !_configurationManager.GetCVar(CCVars.ParallaxEnabled))
            return;

        var layers = _parallax.GetParallaxLayers(mapId);
        var realTime = (float) _timing.RealTime.TotalSeconds;

        foreach (var layer in layers)
        {
            ShaderInstance? shader;

            if (!string.IsNullOrEmpty(layer.Config.Shader))
                shader = _prototypeManager.Index<ShaderPrototype>(layer.Config.Shader).Instance();
            else
                shader = null;

            worldHandle.UseShader(shader);
            var tex = layer.Texture;

            // Size of the texture in world units.
            var size = (tex.Size / (float) EyeManager.PixelsPerMeter) * layer.Config.Scale;

            // The "home" position is the effective origin of this layer.
            // Parallax shifting is relative to the home, and shifts away from the home and towards the Eye centre.
            // The effects of this are such that a slowness of 1 anchors the layer to the centre of the screen, while a slowness of 0 anchors the layer to the world.
            // (For values 0.0 to 1.0 this is in effect a lerp, but it's deliberately unclamped.)
            // The ParallaxAnchor adapts the parallax for station positioning and possibly map-specific tweaks.
            var home = layer.Config.WorldHomePosition + _manager.ParallaxAnchor;
            var scrolled = layer.Config.Scrolling * realTime;

            // Origin - start with the parallax shift itself.
            var originBL = (eyePosition - home) * layer.Config.Slowness + scrolled;

            // Place at the home.
            originBL += home;

            // Adjust.
            originBL += layer.Config.WorldAdjustPosition;

            // Centre the image.
            originBL -= size / 2;

            if (layer.Config.Tiled)
            {
                // Remove offset so we can floor.
                var flooredBL = worldAabb.BottomLeft - originBL;

                // Floor to background size.
                flooredBL = (flooredBL / size).Floored() * size;

                // Re-offset.
                flooredBL += originBL;

                for (var x = flooredBL.X; x < worldAabb.Right; x += size.X)
                {
                    for (var y = flooredBL.Y; y < worldAabb.Top; y += size.Y)
                    {
                        worldHandle.DrawTextureRect(tex, Box2.FromDimensions(new Vector2(x, y), size));
                    }
                }
            }
            else
            {
                worldHandle.DrawTextureRect(tex, Box2.FromDimensions(originBL, size));
            }
        }
    }
}

