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
    /// Perceptual (sRGB) blackening strength stacked per Z-level downward.
    /// Perceived brightness at depth -n scales as (1 - alpha)^n (converted to linear space for sRGB targets).
    /// </summary>
    public static readonly CVarDef<float> ZDarkenAlphaPerLevel =
        CVarDef.Create("oxyd.zlevels.darken_alpha_per_level", 0.38f, CVar.CLIENTONLY | CVar.ARCHIVE);

    /// <summary>
    /// Maximum number of Z-levels below the player's current deck to render.
    /// </summary>
    public static readonly CVarDef<int> ZMaxBelowRender =
        CVarDef.Create("oxyd.zlevels.max_below_render", 5, CVar.CLIENTONLY | CVar.ARCHIVE);

    /// <summary>
    /// Maximum refresh rate (Hz) for auxiliary Z-level viewport renders (lower decks, stair portals, Look-Up overlay).
    /// Intermediate display frames reuse the overscanned auxiliary render via world-space reprojection for smooth movement.
    /// </summary>
    public static readonly CVarDef<float> ZAuxMaxFps =
        CVarDef.Create("oxyd.zlevels.aux_max_fps", 60f, CVar.CLIENTONLY | CVar.ARCHIVE);

    /// <summary>
    /// Maximum number of Z-levels below a viewer evaluated by chunk-verified multi-Z PVS.
    /// </summary>
    public static readonly CVarDef<int> ZPvsMaxBelow =
        CVarDef.Create("oxyd.zlevels.pvs_max_below", 5, CVar.SERVERONLY);

    /// <summary>
    /// Maximum re-evaluation frequency (Hz) for ZVisibilityPvsSystem per viewer.
    /// </summary>
    public static readonly CVarDef<float> ZPvsUpdateHz =
        CVarDef.Create("oxyd.zlevels.pvs_update_hz", 5f, CVar.SERVERONLY);

    /// <summary>
    /// Seconds to retain a deck PVS eye after nearby openings leave view range, preventing enter/exit thrash.
    /// </summary>
    public static readonly CVarDef<float> ZPvsHysteresisSeconds =
        CVarDef.Create("oxyd.zlevels.pvs_hysteresis_seconds", 4.0f, CVar.SERVERONLY);

    /// <summary>
    /// Look-up visualization mode: 0 = Overlay (renders Deck +1 over Deck 0 like stairs),
    /// 1 = EyeAbove (shifts the player's camera eye onto Deck +1).
    /// </summary>
    public static readonly CVarDef<int> ZLookUpMode =
        CVarDef.Create("oxyd.zlevels.lookup_mode", 0, CVar.ARCHIVE | CVar.REPLICATED | CVar.SERVER);

    /// <summary>
    /// Opacity of the Deck +1 overlay when using Look-Up Overlay mode (0).
    /// </summary>
    public static readonly CVarDef<float> ZLookUpOverlayAlpha =
        CVarDef.Create("oxyd.zlevels.lookup_overlay_alpha", 0.78f, CVar.CLIENTONLY | CVar.ARCHIVE);

    /// <summary>
    /// Diagnostic client FPS logging interval in seconds (0 = disabled).
    /// </summary>
    public static readonly CVarDef<float> PerfFpsLogInterval =
        CVarDef.Create("oxyd.perf.fps_log_interval", 0f, CVar.CLIENTONLY);

#if DEBUG
    public static readonly CVarDef<bool> DebugGunLogging =
        CVarDef.Create("oxydgun.debug_logging", false, CVar.CLIENT | CVar.SERVER);
#endif
}
