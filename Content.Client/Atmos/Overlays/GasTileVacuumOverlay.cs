using System.Numerics;
using Content.Client._Oxyd.ZLevels.Rendering;
using Content.Client.Graphics;
using Content.Shared.Atmos;
using Content.Shared.Atmos.Components;
using Content.Shared.Atmos.EntitySystems;
using Content.Shared.CCVar;
using Robust.Client.Graphics;
using Robust.Shared.Configuration;
using Robust.Shared.Enums;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Prototypes;
using Color = Robust.Shared.Maths.Color;

namespace Content.Client.Atmos.Overlays;

/// <summary>
/// Overlay responsible for rendering vacuum overlay.
/// </summary>
public sealed partial class GasTileVacuumOverlay : Overlay
{
    /// <summary>
    /// Draw before other overlays so the vacuum shader does not desaturate them.
    /// </summary>
    public const int ContentZIndex = -1;

    public override bool RequestScreenTexture { get; set; } = true;
    private static readonly ProtoId<ShaderPrototype> UnshadedShader = "unshaded";
    private static readonly ProtoId<ShaderPrototype> VacuumOverlayShader = "VacuumDesaturation";
    private static readonly Color EmptyColor = new(0, 0, 0, 0);
    private static readonly Color MarkerColor = new(255f, 0, 0);

    [Dependency] private IEntityManager _entManager = default!;
    [Dependency] private IPrototypeManager _proto = default!;
    [Dependency] private IClyde _clyde = default!;
    [Dependency] private IConfigurationManager _configManager = default!;

    private readonly SharedMapSystem _maps;
    private readonly SharedTransformSystem _xformSys;
    private readonly ShaderInstance _unshader;
    private readonly ShaderInstance _shader;

    private List<Entity<MapGridComponent>> _intersectingGrids = new();
    private readonly List<(Matrix3x2 Matrix, Box2 Rect)> _vacuumDrawsScratch = new(64);
    private readonly OverlayResourceCache<CachedResources> _resources = new();

    // Overlay settings
    private float _intensity; // overlay intensity. 0.0f = turned off, 1.0f = full grayscale

    public override OverlaySpace Space => OverlaySpace.WorldSpace;

    public GasTileVacuumOverlay()
    {
        IoCManager.InjectDependencies(this);
        ZIndex = ContentZIndex;
        _maps = _entManager.System<SharedMapSystem>();
        _xformSys = _entManager.System<SharedTransformSystem>();

        _unshader = _proto.Index(UnshadedShader).Instance();
        _shader = _proto.Index(VacuumOverlayShader).InstanceUnique();
        _configManager.OnValueChanged(CCVars.VacuumOverlayIntensity, SetVacuumOverlayIntensity, invokeImmediately: true);
    }

    private void SetVacuumOverlayIntensity(float intensity)
    {
        _intensity = MathHelper.Clamp(intensity, 0f, 1f);
        _shader.SetParameter("intensity", _intensity);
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

        // Scan visible tiles BEFORE allocating/binding/clearing the full-resolution FBO so pressurized
        // rooms with zero vacuum tiles pay zero GPU/FBO overhead.
        _vacuumDrawsScratch.Clear();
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
                    if (tileGas.ByteGasTemperature.Value != ThermalByte.StateVacuum)
                        continue;

                    var tilePosition = chunk.Origin + (enumerator.X, enumerator.Y);
                    if (!localBounds.Contains(tilePosition))
                        continue;

                    _vacuumDrawsScratch.Add((
                        gridEntToViewportLocal,
                        Box2.CenteredAround(tilePosition + grid.Comp.TileSizeHalfVector, grid.Comp.TileSizeVector)));
                }
            }
        }

        if (_vacuumDrawsScratch.Count == 0)
            return false;

        var res = _resources.GetForViewport(args.Viewport, static _ => new CachedResources());
        var target = args.Viewport.RenderTarget;

        // Probably the resolution of the game window changed, remake the textures.
        if (res.VacuumTarget?.Texture.Size != target.Size)
        {
            res.VacuumTarget?.Dispose();
            res.VacuumTarget = _clyde.CreateRenderTarget(
                target.Size,
                new RenderTargetFormatParameters(RenderTargetColorFormat.Rgba8Srgb),
                name: $"{nameof(GasTileVacuumOverlay)}-blur");
        }

        var worldHandle = args.WorldHandle;
        args.WorldHandle.RenderInRenderTarget(res.VacuumTarget,
            () =>
            {
                worldHandle.UseShader(_unshader);
                for (var i = 0; i < _vacuumDrawsScratch.Count; i++)
                {
                    var (matrix, rect) = _vacuumDrawsScratch[i];
                    worldHandle.SetTransform(matrix);
                    worldHandle.DrawRect(rect, MarkerColor);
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

        if (ScreenTexture is null || res.VacuumTarget is null)
            return;

        _shader.SetParameter("SCREEN_TEXTURE", ScreenTexture);

        args.WorldHandle.UseShader(_shader);
        args.WorldHandle.DrawTextureRect(res.VacuumTarget.Texture, args.WorldBounds);

        args.WorldHandle.UseShader(null);
        args.WorldHandle.SetTransform(Matrix3x2.Identity);
    }

    protected override void DisposeBehavior()
    {
        _resources.Dispose();

        _configManager.UnsubValueChanged(CCVars.VacuumOverlayIntensity, SetVacuumOverlayIntensity);
        base.DisposeBehavior();
    }

    internal sealed class CachedResources : IDisposable
    {
        public IRenderTexture? VacuumTarget;

        public void Dispose()
        {
            VacuumTarget?.Dispose();
        }
    }
}
