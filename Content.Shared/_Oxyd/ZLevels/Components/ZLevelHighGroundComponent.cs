using System.Numerics;
using Robust.Shared.GameStates;

namespace Content.Shared._Oxyd.ZLevels.Components;

/// <summary>
/// Defines a 1D vertical height profile across a tile (used for stairs and inclined conveyor ramps).
/// Entities walking onto this tile smoothly interpolate along <see cref="HeightCurve"/>.
/// </summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
public sealed partial class ZLevelHighGroundComponent : Component
{
    /// <summary>
    /// Sampled heights along the entity's local forward axis (+Y in local entity space before rotation, or -Y depending on orientation).
    /// Values span [0.0, 1.0]. For example [0.0, 0.5, 1.0] defines a linear full-deck ramp.
    /// </summary>
    [DataField, AutoNetworkedField]
    public List<float> HeightCurve = new() { 0f, 0.5f, 1f };

    /// <summary>
    /// When true, entities stepping down the ramp stay stuck to the slope rather than becoming airborne.
    /// </summary>
    [DataField, AutoNetworkedField]
    public bool Stick = true;

    /// <summary>
    /// Optional corner ramp interpolation mode.
    /// </summary>
    [DataField, AutoNetworkedField]
    public bool Corner;

    /// <summary>
    /// Evaluates the surface height at a world-space offset relative to the high-ground entity's center.
    /// Local +Y (South=0, North=+Y depending on transform rotation) maps [-0.5, +0.5] to progress [0, 1].
    /// </summary>
    public float EvaluateHeight(Vector2 offsetFromEntityCenter, Angle entityLocalRotation)
    {
        if (HeightCurve.Count == 0)
            return 0f;

        if (HeightCurve.Count == 1)
            return HeightCurve[0];

        // Rotate offset into entity-local space where +Y is the ascent direction (default North/Up).
        var local = (-entityLocalRotation).RotateVec(offsetFromEntityCenter);

        float t;
        if (Corner)
        {
            var tx = Math.Clamp(local.X + 0.5f, 0f, 1f);
            var ty = Math.Clamp(local.Y + 0.5f, 0f, 1f);
            t = Math.Max(tx, ty);
        }
        else
        {
            t = Math.Clamp(local.Y + 0.5f, 0f, 1f);
        }

        var scaled = t * (HeightCurve.Count - 1);
        var idx = (int) MathF.Floor(scaled);
        if (idx >= HeightCurve.Count - 1)
            return HeightCurve[^1];

        var frac = scaled - idx;
        return MathHelper.Lerp(HeightCurve[idx], HeightCurve[idx + 1], frac);
    }
}
