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

#if DEBUG
    public static readonly CVarDef<bool> DebugGunLogging =
        CVarDef.Create("oxydgun.debug_logging", false, CVar.CLIENT | CVar.SERVER);
#endif
}
