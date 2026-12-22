namespace Content.Shared._Oxyd.Sanity;

/// <summary>
/// Shared base class for sanity logic and helper calculations.
/// </summary>
public abstract partial class SharedSanitySystem : EntitySystem
{
    public const float MaxInsight = 100f;
    public const int SanitySourceCount = 6;

    /// <summary>
    /// Returns normalized sanity in [0, 1] relative to <see cref="SanityComponent.MinSanity"/> and <see cref="SanityComponent.MaxSanity"/>.
    /// </summary>
    public float GetSanityPercent(SanityComponent comp)
    {
        var range = comp.MaxSanity - comp.MinSanity;
        if (range <= float.Epsilon)
            return comp.Sanity >= comp.MaxSanity ? 1f : 0f;

        return Math.Clamp((comp.Sanity - comp.MinSanity) / range, 0f, 1f);
    }

    /// <summary>
    /// Maps sanity percentage to an icon severity index from 0 (full sanity) to <paramref name="maxState"/> (critical/zero sanity).
    /// </summary>
    public int GetSanityIconStateIndex(SanityComponent comp, int maxState = 6)
    {
        if (maxState <= 0)
            return 0;

        var missing = 1f - GetSanityPercent(comp);
        return Math.Clamp((int)MathF.Round(missing * maxState), 0, maxState);
    }

    /// <summary>
    /// Returns true if the entity currently has either a completed rest ready to claim or an unfulfilled desire/accumulated rest to focus early.
    /// </summary>
    public bool CanFocusInsight(SanityComponent comp)
    {
        return comp.RestCompleted > 0 ||
               comp.RestAccumulated > 0 ||
               !string.IsNullOrEmpty(comp.DesireDescription);
    }
}
