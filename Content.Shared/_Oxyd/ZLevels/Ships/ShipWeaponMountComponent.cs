using Robust.Shared.GameStates;
using Robust.Shared.Prototypes;

namespace Content.Shared._Oxyd.ZLevels.Ships;

/// <summary>
/// Mounted ship weapon capable of firing 3D ballistic or hitscan shots across Z-levels from its deck,
/// constrained by physical elevation/depression limits relative to the horizontal plane.
/// </summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
public sealed partial class ShipWeaponMountComponent : Component
{
    /// <summary>
    /// Physical spacing between adjacent ship decks in meters (used to convert degrees to Z-slope).
    /// </summary>
    public const float PhysicalDeckHeightMeters = 2.5f;

    /// <summary>
    /// Display name shown on the multi-Z ship weapons console.
    /// </summary>
    [DataField, AutoNetworkedField]
    public string MountName = "Ship Turret";

    /// <summary>
    /// Local Z height of the turret barrel on its mounted deck (<c>[0, 1)</c>).
    /// </summary>
    [DataField, AutoNetworkedField]
    public float MuzzleLocalZ = 0.50f;

    /// <summary>
    /// Minimum depression angle in degrees (negative = aiming down toward lower Z-levels).
    /// </summary>
    [DataField, AutoNetworkedField]
    public float MinElevationDeg = -20f;

    /// <summary>
    /// Maximum elevation angle in degrees (positive = aiming up toward upper Z-levels).
    /// </summary>
    [DataField, AutoNetworkedField]
    public float MaxElevationDeg = 20f;

    /// <summary>
    /// Projectile or hitscan prototype spawned when fired.
    /// </summary>
    [DataField]
    public EntProtoId ProjectilePrototype = "ProjectileOxyd";

    /// <summary>
    /// Horizontal muzzle velocity in m/s (for ballistic projectiles).
    /// </summary>
    [DataField, AutoNetworkedField]
    public float ProjectileSpeed = 35f;

    /// <summary>
    /// Minimum time between shots in seconds.
    /// </summary>
    [DataField, AutoNetworkedField]
    public float CooldownSeconds = 0.6f;

    /// <summary>
    /// Maximum effective engagement range in meters.
    /// </summary>
    [DataField, AutoNetworkedField]
    public float MaxRange = 220f;

    /// <summary>
    /// If true, fires an instant 3D multi-Z hitscan ray instead of a ballistic projectile.
    /// </summary>
    [DataField, AutoNetworkedField]
    public bool IsHitscan;

    /// <summary>
    /// Server-authoritative next allowed fire time.
    /// </summary>
    [ViewVariables]
    public TimeSpan NextFireTime = TimeSpan.Zero;

    public static float DegreesToZDeltaPerMeter(float degrees)
    {
        var clamped = Math.Clamp(degrees, -85f, 85f);
        return MathF.Tan(clamped * (MathF.PI / 180f)) / PhysicalDeckHeightMeters;
    }

    public static bool IsZDeltaWithinLimits(float zDeltaPerMeter, float minElevationDeg, float maxElevationDeg)
    {
        var minSlope = DegreesToZDeltaPerMeter(minElevationDeg);
        var maxSlope = DegreesToZDeltaPerMeter(maxElevationDeg);
        return zDeltaPerMeter >= minSlope - 1e-4f && zDeltaPerMeter <= maxSlope + 1e-4f;
    }

    public bool IsZDeltaWithinLimits(float zDeltaPerMeter)
    {
        return IsZDeltaWithinLimits(zDeltaPerMeter, MinElevationDeg, MaxElevationDeg);
    }
}
