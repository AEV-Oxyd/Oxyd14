using System.Numerics;
using Robust.Client.Graphics;
using Robust.Shared.Graphics;
using Robust.Shared.Map;

namespace Content.Client._Oxyd.ZLevels.Rendering;

/// <summary>
/// Strictly aligned top-down auxiliary eye used by <c>ScalingViewport</c> when rendering
/// lower darkened Z-levels or stair portal insets.
/// Maintains exact projection alignment relative to the primary eye.
/// </summary>
public sealed class OxydZEye : Robust.Shared.Graphics.Eye
{
    /// <summary>
    /// Integer depth of the map this eye is currently rendering.
    /// </summary>
    public int Depth { get; set; }

    /// <summary>
    /// False for lower dimmed decks and stair portal passes so HUD/post-process overlays
    /// (health bars, status icons, do-afters, greyscale/noir, AO, heat/vacuum) do not duplicate or overdraw.
    /// </summary>
    public bool IsPrimary { get; set; }

    /// <summary>
    /// True only on the bottom-most visible deck pass so space parallax renders once underneath the stack.
    /// </summary>
    public bool DrawParallax { get; set; }

    public void CopyAlignedFrom(
        IEye source,
        MapId targetMapId,
        int depth,
        bool isPrimary,
        bool drawParallax,
        bool? drawFovOverride = null)
    {
        Position = new MapCoordinates(source.Position.Position, targetMapId);
        Rotation = source.Rotation;
        Zoom = source.Zoom;
        Scale = source.Scale;
        Offset = source.Offset;
        DrawFov = drawFovOverride ?? (isPrimary && source.DrawFov);
        DrawLight = source.DrawLight;
        Depth = depth;
        IsPrimary = isPrimary;
        DrawParallax = drawParallax;
    }

    /// <summary>
    /// Aligns the auxiliary eye to render a cropped viewport sub-rectangle centered at <paramref name="cropCenterWorld"/>
    /// while keeping <see cref="Position"/> equal to <paramref name="source"/>'s world position so space parallax
    /// stays seamlessly locked to the primary camera.
    /// </summary>
    public void CopyAlignedCroppedFrom(
        IEye source,
        MapId targetMapId,
        int depth,
        Vector2 cropCenterWorld,
        bool isPrimary,
        bool drawParallax)
    {
        Position = new MapCoordinates(source.Position.Position, targetMapId);
        Rotation = source.Rotation;
        Zoom = source.Zoom;
        Scale = source.Scale;
        Offset = cropCenterWorld - source.Position.Position;
        DrawFov = isPrimary && source.DrawFov;
        DrawLight = source.DrawLight;
        Depth = depth;
        IsPrimary = isPrimary;
        DrawParallax = drawParallax;
    }
}

/// <summary>
/// Per-pass lightmap source descriptor passed from <c>ScalingViewport</c> to
/// <see cref="ZLightTransmissionOverlay"/> during <c>OverlaySpace.BeforeLighting</c>.
/// </summary>
public readonly record struct ZLightTransmissionSource(
    EntityUid SourceMapUid,
    MapId SourceMapId,
    Texture SourceLightTexture,
    Texture? SubtractLightTexture,
    Texture? AmbientLightTexture,
    Vector2 AmbientUvOffset,
    Vector2 AmbientUvScale,
    Matrix3x2 SourceWorldToLocal,
    Vector2i SourceLightSize,
    int DepthSteps,
    bool IsDownwardFromAbove);

/// <summary>
/// Thread-local/main-thread render pass state checked by <c>ParallaxOverlay</c> and
/// <see cref="ZLightTransmissionOverlay"/> while multi-Z viewports are rendering.
/// </summary>
public static class ZLevelRenderContext
{
    public static bool SuppressParallax { get; set; }

    /// <summary>
    /// Optional viewport-local scissor rectangle to leave transparent (unfilled by parallax)
    /// during the primary Deck 0 render pass when lower decks only occupy a cropped sub-region
    /// of the screen. Parallax is drawn everywhere outside this rectangle so space tiles outside
    /// the lower-deck crop never turn black.
    /// </summary>
    public static UIBox2i? ParallaxHoleRect { get; set; }

    /// <summary>
    /// Bottom-most visible lower map used for seamless space parallax outside <see cref="ParallaxHoleRect"/>.
    /// </summary>
    public static EntityUid ParallaxOverrideMapUid { get; set; } = EntityUid.Invalid;

    /// <summary>
    /// Map ID corresponding to <see cref="ParallaxOverrideMapUid"/>.
    /// </summary>
    public static MapId ParallaxOverrideMapId { get; set; } = MapId.Nullspace;

    /// <summary>
    /// Active adjacent-deck lightmap source for the currently executing <c>IClydeViewport.Render()</c> pass.
    /// Set by <c>ScalingViewport</c> immediately before rendering a deck and reset in a <c>finally</c> block.
    /// </summary>
    public static ZLightTransmissionSource? ActiveLightSource { get; set; }

    /// <summary>
    /// True during the primary viewport pass when a normal player is looking up in <c>EyeAbove</c> mode,
    /// instructing <see cref="ZLookUpOcclusionOverlay"/> to black out roof-blocked and angle-occluded Deck +1 tiles.
    /// </summary>
    public static bool LookUpEyeAboveOccluded { get; set; }
}
