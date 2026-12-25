using Robust.Shared.Graphics;

namespace Content.Client._Oxyd.ZLevels.Rendering;

/// <summary>
/// Strictly aligned top-down auxiliary eye used by <c>ScalingViewport</c> when rendering
/// lower darkened Z-levels or upper stair portal insets.
/// Maintains exact 1:1 projection alignment (Scale = 1.0, Offset = 0.0 relative to primary eye).
/// </summary>
public sealed class OxydZEye : Robust.Shared.Graphics.Eye
{
    /// <summary>
    /// Integer depth of the map this eye is currently rendering.
    /// </summary>
    public int Depth { get; set; }

    /// <summary>
    /// False for lower dimmed decks and upper stair passes so HUD/post-process overlays
    /// (health bars, status icons, do-afters, greyscale/noir) do not duplicate or overdraw.
    /// </summary>
    public bool IsPrimary { get; set; }

    /// <summary>
    /// True only on the bottom-most visible deck pass so space parallax renders once underneath the stack.
    /// </summary>
    public bool DrawParallax { get; set; }

    public void CopyAlignedFrom(IEye source, Robust.Shared.Map.MapId targetMapId, int depth, bool isPrimary, bool drawParallax)
    {
        Position = new Robust.Shared.Map.MapCoordinates(source.Position.Position, targetMapId);
        Rotation = source.Rotation;
        Zoom = source.Zoom;
        Scale = source.Scale;
        Offset = source.Offset;
        DrawFov = isPrimary && source.DrawFov;
        DrawLight = source.DrawLight;
        Depth = depth;
        IsPrimary = isPrimary;
        DrawParallax = drawParallax;
    }
}

/// <summary>
/// Thread-local/main-thread render pass state checked by <c>ParallaxOverlay</c> when Deck 0
/// renders with the primary <c>IEye</c> onto a transparent scratch render target.
/// </summary>
public static class ZLevelRenderContext
{
    public static bool SuppressParallax { get; set; }
}
