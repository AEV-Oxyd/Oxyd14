using System.Numerics;
using Content.Client._Oxyd.ZLevels.Rendering;
using Content.Client.Atmos.EntitySystems;
using Content.Client.Graphics;
using Content.Client.Resources;
using Content.Shared.Atmos;
using Content.Shared.Atmos.Components;
using Content.Shared.Atmos.EntitySystems;
using Content.Shared.CCVar;
using Robust.Client.Graphics;
using Robust.Client.ResourceManagement;
using Robust.Shared.Configuration;
using Robust.Shared.Enums;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Prototypes;
using Color = Robust.Shared.Maths.Color;
using Texture = Robust.Client.Graphics.Texture;

namespace Content.Client.Atmos.Overlays;

/// <summary>
///     Overlay responsible for rendering heat distortion shader.
/// </summary>
public sealed partial class GasTileHeatBlurOverlay : Overlay
{
    public override bool RequestScreenTexture { get; set; } = true;
    private static readonly ProtoId<ShaderPrototype> UnshadedShader = "unshaded";
    private static readonly ProtoId<ShaderPrototype> HeatOverlayShader = "HeatBlur";

    private static readonly Color EmptyColor = new(0, 0, 0, 0);
    private static readonly Color MarkerColor = new(255f, 0, 0);

    [Dependency] private IEntityManager _entManager = default!;
    [Dependency] private IPrototypeManager _proto = default!;
    [Dependency] private IClyde _clyde = default!;
    [Dependency] private IConfigurationManager _configManager = default!;
    [Dependency] private IResourceCache _resourceCache = default!;

    private readonly SharedMapSystem _maps;
    private readonly SharedTransformSystem _xformSys;
    private readonly ShaderInstance _shader;

    private readonly Texture _noiseTexture;
    private readonly Texture _heatGradientTexture;
    private List<Entity<MapGridComponent>> _intersectingGrids = new();
    private readonly List<(Matrix3x2 Matrix, Box2 Bounds, Color Color)> _heatDrawsScratch = new(64);
    private readonly OverlayResourceCache<CachedResources> _resources = new();

    // Overlay settings
    private const float
        ShaderSpilling = 2.5f; // for example 4f - spills shader one tile from hotspot, 2.5f - spills it half tile

    private const float ShaderStrength = 0.04f; // Makes waves stronger
    private const float ShaderScale = 1f; // Makes more waves
    private const float ShaderSpeed = 0.4f; // Makes waves run faster

    // Overlay settings for reduced motion setting
    private const float ShaderStrengthForReducedMotion = 0.01f;
    private const float ShaderScaleReducedMotion = 0.5f;
    private const float ShaderSpeedReducedMotion = 0.25f;

    private const int MinDistortionTemp = 300; // Distortion starts to show up at this temperature in Kelvins
    private const int MaxDistortionTemp = 2000; // Maximum distortion strength at this temperature in Kelvins

    public override OverlaySpace Space => OverlaySpace.WorldSpace;

    public GasTileHeatBlurOverlay()
    {
        IoCManager.InjectDependencies(this);
        _maps = _entManager.System<SharedMapSystem>();
        _xformSys = _entManager.System<SharedTransformSystem>();

        _noiseTexture = _resourceCache.GetTexture("/Textures/Effects/HeatBlur/perlin_noise.png");
        _heatGradientTexture = _resourceCache.GetTexture("/Textures/Effects/HeatBlur/soft_circle.png");

        _shader = _proto.Index(HeatOverlayShader).InstanceUnique();
        _configManager.OnValueChanged(CCVars.DisableHeatDistortion, SetReducedMotion, invokeImmediately: true);
    }

    private void SetReducedMotion(bool reducedMotion)
    {
        _shader.SetParameter("strength_scale", reducedMotion ? ShaderStrengthForReducedMotion : ShaderStrength);
        _shader.SetParameter("spatial_scale", reducedMotion ? ShaderScaleReducedMotion : ShaderScale);
        _shader.SetParameter("speed_scale", reducedMotion ? ShaderSpeedReducedMotion : ShaderSpeed);
    }

    protected override bool BeforeDraw(in OverlayDrawArgs args)
    {
        if (args.MapId == MapId.Nullspace || args.Viewport.Eye is OxydZEye { IsPrimary: false })
            return false;

        if (_entManager.Count<GasTileOverlayComponent>() == 0)
            return false;

        var overlayQuery = _entManager.GetEntityQuery<GasTileOverlayComponent>();
        var mapId = args.MapId;
        var worldAABB = args.WorldAABB;
        var worldBounds = args.WorldBounds;
        var worldToViewportLocal = args.Viewport.GetWorldToLocalMatrix();

        // Scan visible tiles BEFORE allocating/binding/clearing the full-resolution FBO so normal
        // rooms with zero heat distortion pay zero GPU/FBO overhead.
        _heatDrawsScratch.Clear();
        _intersectingGrids.Clear();
        _maps.FindGridsIntersecting(mapId, worldAABB, ref _intersectingGrids);

        foreach (var grid in _intersectingGrids)
        {
            if (!overlayQuery.TryGetComponent(grid.Owner, out var comp) || comp.Chunks.Count == 0)
                continue;

            var (_, _, gridEntToWorld, worldToGridLocal) = _xformSys.GetWorldPositionRotationMatrixWithInv(grid.Owner);
            var gridEntToViewportLocal = gridEntToWorld * worldToViewportLocal;

            var floatBounds = worldToGridLocal.TransformBox(worldBounds).Enlarged(grid.Comp.TileSize);
            var localBounds = new Box2i(
                (int)MathF.Floor(floatBounds.Left),
                (int)MathF.Floor(floatBounds.Bottom),
                (int)MathF.Ceiling(floatBounds.Right),
                (int)MathF.Ceiling(floatBounds.Top));

            foreach (var chunk in comp.Chunks.Values)
            {
                if (chunk.Origin.X + SharedGasTileOverlaySystem.ChunkSize <= localBounds.Left ||
                    chunk.Origin.X > localBounds.Right ||
                    chunk.Origin.Y + SharedGasTileOverlaySystem.ChunkSize <= localBounds.Bottom ||
                    chunk.Origin.Y > localBounds.Top)
                {
                    continue;
                }

                var enumerator = new GasChunkEnumerator(chunk);
                while (enumerator.MoveNext(out var tileGas))
                {
                    var strength = GetHeatDistortionStrength(tileGas.ByteGasTemperature);
                    if (strength <= 0f)
                        continue;

                    var tilePosition = chunk.Origin + (enumerator.X, enumerator.Y);
                    if (!localBounds.Contains(tilePosition))
                        continue;

                    _heatDrawsScratch.Add((
                        gridEntToViewportLocal,
                        Box2.CenteredAround(tilePosition + grid.Comp.TileSizeHalfVector, grid.Comp.TileSizeVector * ShaderSpilling),
                        new Color(strength, 0f, 0f)));
                }
            }
        }

        if (_heatDrawsScratch.Count == 0)
            return false;

        var res = _resources.GetForViewport(args.Viewport, static _ => new CachedResources());
        var target = args.Viewport.RenderTarget;

        // Probably the resolution of the game window changed, remake the textures.
        if (res.HeatTarget?.Texture.Size != target.Size)
        {
            res.HeatTarget?.Dispose();
            res.HeatTarget = _clyde.CreateRenderTarget(
                target.Size,
                new RenderTargetFormatParameters(RenderTargetColorFormat.Rgba8Srgb),
                name: nameof(GasTileHeatBlurOverlaySystem));
        }

        var worldHandle = args.WorldHandle;
        var unshaded = _proto.Index(UnshadedShader).Instance();

        args.WorldHandle.RenderInRenderTarget(res.HeatTarget,
            () =>
            {
                worldHandle.UseShader(unshaded);
                for (var i = 0; i < _heatDrawsScratch.Count; i++)
                {
                    var (matrix, rect, col) = _heatDrawsScratch[i];
                    worldHandle.SetTransform(matrix);
                    worldHandle.DrawTextureRect(_heatGradientTexture, rect, col);
                }
                worldHandle.UseShader(null);
                worldHandle.SetTransform(Matrix3x2.Identity);
            },
            EmptyColor);

        return true;
    }

    protected override void Draw(in OverlayDrawArgs args)
    {
        var res = _resources.GetForViewport(args.Viewport, static _ => new CachedResources());

        if (ScreenTexture is null || res.HeatTarget is null)
            return;

        _shader.SetParameter("SCREEN_TEXTURE", ScreenTexture);
        _shader.SetParameter("NOISE_TEXTURE", _noiseTexture);

        args.WorldHandle.UseShader(_shader);
        args.WorldHandle.DrawTextureRect(res.HeatTarget.Texture, args.WorldBounds);
    }

    protected override void DisposeBehavior()
    {
        _resources.Dispose();

        _configManager.UnsubValueChanged(CCVars.DisableHeatDistortion, SetReducedMotion);
        base.DisposeBehavior();
    }

    /// <summary>
    /// Gets the strength of the heat distortion effect based on the temperature of the tile.
    /// The strength is a value between 0 and 1, where 0 means no distortion and 1 means maximum distortion.
    /// </summary>
    /// <param name="temp">The temperature of the tile.</param>
    /// <returns>The strength of the heat distortion effect.</returns>
    /// <seealso cref="ThermalByte"/>
    private static float GetHeatDistortionStrength(ThermalByte temp)
    {
        if (!temp.TryGetTemperature(out var kelvinTemp))
        {
            return 0f;
        }

        var strength = (kelvinTemp - MinDistortionTemp) / (MaxDistortionTemp - MinDistortionTemp);

        return MathHelper.Clamp01(strength);
    }

    internal sealed class CachedResources : IDisposable
    {
        public IRenderTexture? HeatTarget;
        public void Dispose()
        {
            HeatTarget?.Dispose();
        }
    }
}
