using Robust.Shared.Configuration;

namespace Content.Shared._Oxyd;

[CVarDefs]
public sealed class OxydCvars
{
    public static readonly CVarDef<int> maxPastTicks =
        CVarDef.Create("oxydpred.maxPastTicks", 15, CVar.ARCHIVE | CVar.REPLICATED | CVar.SERVER);

    public static readonly CVarDef<int> maxFutureTicks =
        CVarDef.Create("oxydpred.maxFutureTicks", 15, CVar.ARCHIVE | CVar.REPLICATED | CVar.SERVER);

    public static readonly CVarDef<int> MaxHitClaimAgeMs =
        CVarDef.Create("oxydgun.max_hit_claim_age_ms", 200, CVar.SERVERONLY);

    public static readonly CVarDef<int> MaxHitClaimTicksBehind =
        CVarDef.Create("oxydgun.max_hit_claim_ticks_behind", 8, CVar.SERVERONLY);

    public static readonly CVarDef<int> HistoryMaxTicks =
        CVarDef.Create("oxydgun.history_max_ticks", 24, CVar.SERVERONLY);

    public static readonly CVarDef<float> HitValidationTolerance =
        CVarDef.Create("oxydgun.hit_validation_tolerance", 0.35f, CVar.SERVERONLY);

    public static readonly CVarDef<float> ShooterPosValidationTolerance =
        CVarDef.Create("oxydgun.shooter_pos_tolerance", 1.75f, CVar.SERVERONLY);

    public static readonly CVarDef<int> MaxBulletWarpTicks =
        CVarDef.Create("oxydgun.max_bullet_warp_ticks", 15, CVar.SERVERONLY);

    /// <summary>
    /// When enabled, automatically resets the client's self-limb selector back to Chest
    /// after an interaction if a non-Chest self limb was selected.
    /// </summary>
    public static readonly CVarDef<bool> AutoResetSelfLimb =
        CVarDef.Create("oxyd.auto_reset_self_limb", true, CVar.CLIENTONLY | CVar.ARCHIVE);

    /// <summary>
    /// Alpha of the semi-transparent blackening quad stacked per Z-level downward.
    /// Brightness at depth -n scales as (1 - alpha)^n.
    /// </summary>
    public static readonly CVarDef<float> ZDarkenAlphaPerLevel =
        CVarDef.Create("oxyd.zlevels.darken_alpha_per_level", 0.26f, CVar.CLIENTONLY | CVar.ARCHIVE);

    /// <summary>
    /// Maximum number of Z-levels below the player's current deck to render.
    /// </summary>
    public static readonly CVarDef<int> ZMaxBelowRender =
        CVarDef.Create("oxyd.zlevels.max_below_render", 5, CVar.CLIENTONLY | CVar.ARCHIVE);

    /// <summary>
    /// Maximum number of Z-levels below a viewer evaluated by visibility-filtered PVS.
    /// </summary>
    public static readonly CVarDef<int> ZPvsMaxBelow =
        CVarDef.Create("oxyd.zlevels.pvs_max_below", 5, CVar.SERVERONLY);

    /// <summary>
    /// Maximum re-evaluation frequency (Hz) for ZVisibilityPvsSystem per viewer.
    /// </summary>
    public static readonly CVarDef<float> ZPvsUpdateHz =
        CVarDef.Create("oxyd.zlevels.pvs_update_hz", 5f, CVar.SERVERONLY);

    /// <summary>
    /// Seconds to retain an aperture eye after its lower-deck openings leave LOS, preventing thrash.
    /// </summary>
    public static readonly CVarDef<float> ZPvsHysteresisSeconds =
        CVarDef.Create("oxyd.zlevels.pvs_hysteresis_seconds", 1.5f, CVar.SERVERONLY);

    /// <summary>
    /// Minimum PvsScale applied to pooled lower-deck aperture eyes so LOD never drops in-chunk entities.
    /// </summary>
    public static readonly CVarDef<float> ZMinAperturePvsScale =
        CVarDef.Create("oxyd.zlevels.min_aperture_pvs_scale", 0.25f, CVar.SERVERONLY);

#if DEBUG
    public static readonly CVarDef<bool> DebugGunLogging =
        CVarDef.Create("oxydgun.debug_logging", false, CVar.CLIENT | CVar.SERVER);
#endif
}
