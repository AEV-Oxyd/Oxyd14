using System;
using System.Numerics;
using Content.Client.Graphics;
using Content.Client.Light;
using Content.Shared._Oxyd.ZLevels.Components;
using Content.Shared.Light.Components;
using Robust.Client.Graphics;
using Robust.Shared.Enums;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Robust.Shared.Prototypes;

namespace Content.Client._Oxyd.ZLevels.Rendering;

/// <summary>
/// Runs immediately after Clyde's additive <c>DrawLightsAndFov</c> pass (and before grids/entities draw)
/// on lower multi-Z decks viewed from above (<see cref="OxydZEye.IsPrimary"/> is false).
/// Replaces <c>starlight + light</c> with <c>max(starlight, light)</c> so whichever of starlight or
/// local/transmitted light is lesser is discarded instead of over-brightening lower levels.
/// </summary>
public sealed partial class ZLowerDeckStarlightClampOverlay : Overlay
{
    [Dependency] private IClyde _clyde = default!;
    [Dependency] private ILightManager _lightManager = default!;
    [Dependency] private IOverlayManager _overlayManager = default!;
    [Dependency] private IPrototypeManager _proto = default!;

    private readonly EntityQuery<SpaceLightComponent> _spaceLightQuery;
    private readonly EntityQuery<ZMapComponent> _zMapQuery;

    private static readonly ProtoId<ShaderPrototype> CopyShaderId = "ZDeckCopy";
    private static readonly ProtoId<ShaderPrototype> StarlightMaxShaderId = "ZLightStarlightMax";

    private const int ContentZIndex = -100;

    private readonly OverlayResourceCache<CachedResources> _resources = new();
    private ShaderInstance? _copyShader;
    private ShaderInstance? _starlightMaxShader;

    public override OverlaySpace Space => OverlaySpace.WorldSpaceBelowWorld;

    public ZLowerDeckStarlightClampOverlay(IEntityManager entManager)
    {
        IoCManager.InjectDependencies(this);

        _spaceLightQuery = entManager.GetEntityQuery<SpaceLightComponent>();
        _zMapQuery = entManager.GetEntityQuery<ZMapComponent>();

        ZIndex = ContentZIndex;
    }

    protected override bool BeforeDraw(in OverlayDrawArgs args)
    {
        if (!_lightManager.Enabled || !_lightManager.DrawLighting)
            return false;

        if (args.Viewport.Eye is not OxydZEye { IsPrimary: false })
            return false;

        if (args.MapId == MapId.Nullspace || !args.MapUid.IsValid())
            return false;

        return _zMapQuery.HasComp(args.MapUid) && _spaceLightQuery.HasComp(args.MapUid);
    }

    protected override void Draw(in OverlayDrawArgs args)
    {
        var viewport = args.Viewport;
        var lightSize = viewport.LightRenderTarget.Size;
        if (lightSize.X <= 0 || lightSize.Y <= 0)
            return;

        if (!_overlayManager.TryGetOverlay<BeforeLightTargetOverlay>(out var beforeLightOverlay) ||
            !beforeLightOverlay.TryGetAmbientTexture(
                viewport,
                args.MapId,
                lightSize,
                out var ambientTex,
                out var ambientUvOffset,
                out var ambientUvScale) ||
            ambientTex == null)
        {
            return;
        }

        var res = _resources.GetForViewport(viewport, static _ => new CachedResources());
        if (res.CombinedCopy == null || res.CombinedCopy.Size != lightSize)
        {
            res.CombinedCopy?.Dispose();
            res.CombinedCopy = _clyde.CreateLightRenderTarget(lightSize, "zlight-starlight-clamp-copy", depthStencil: false);
        }

        _copyShader ??= _proto.Index(CopyShaderId).Instance();
        _starlightMaxShader ??= _proto.Index(StarlightMaxShaderId).InstanceUnique();

        var copyShader = _copyShader;
        var maxShader = _starlightMaxShader;
        var fullLightRect = UIBox2.FromDimensions(Vector2.Zero, lightSize);
        var screen = args.RenderHandle.DrawingHandleScreen;

        args.WorldHandle.RenderInRenderTarget(res.CombinedCopy, () =>
        {
            screen.UseShader(copyShader);
            screen.DrawTextureRect(viewport.LightRenderTarget.Texture, fullLightRect);
            screen.UseShader(null);
        }, clearColor: null);

        Texture? transmittedTex = null;
        if (_overlayManager.TryGetOverlay<ZLightTransmissionOverlay>(out var zLightOverlay) &&
            zLightOverlay.TryGetTransmittedTexture(viewport, args.MapId, requireUpwardOnly: false, out var candidateTex) &&
            candidateTex != null &&
            candidateTex.Size == lightSize)
        {
            transmittedTex = candidateTex;
        }

        maxShader.SetParameter("ambientLightMap", ambientTex);
        maxShader.SetParameter("transmittedLightMap", transmittedTex ?? res.CombinedCopy.Texture);
        maxShader.SetParameter("hasTransmittedMap", transmittedTex != null ? 1f : 0f);
        maxShader.SetParameter("ambientUvOffset", ambientUvOffset);
        maxShader.SetParameter("ambientUvScale", ambientUvScale);

        args.WorldHandle.RenderInRenderTarget(viewport.LightRenderTarget, () =>
        {
            screen.UseShader(maxShader);
            screen.DrawTextureRect(res.CombinedCopy.Texture, fullLightRect);
            screen.UseShader(null);
        }, clearColor: null);
    }

    internal static Vector3 ComputeStarlightClampedLight(
        Vector3 combined,
        Vector3 ambient,
        Vector3 transmitted,
        bool hasTransmitted)
    {
        var effTransmitted = hasTransmitted ? transmitted : Vector3.Zero;
        var prePointBase = Vector3.Max(ambient, effTransmitted);
        var pointLights = Vector3.Max(Vector3.Zero, combined - prePointBase);
        var excessStarlight = Vector3.Min(Vector3.Max(Vector3.Zero, ambient - effTransmitted), pointLights);
        return Vector3.Max(Vector3.Zero, combined - excessStarlight);
    }

    protected override void DisposeBehavior()
    {
        _starlightMaxShader?.Dispose();
        _starlightMaxShader = null;
        _copyShader = null;
        _resources.Dispose();
        base.DisposeBehavior();
    }

    private sealed class CachedResources : IDisposable
    {
        public IRenderTexture? CombinedCopy;

        public void Dispose()
        {
            CombinedCopy?.Dispose();
        }
    }
}
