using Robust.Shared.Configuration;

namespace Content.Shared.CCVar;

public sealed partial class CCVars
{
    /// <summary>
    /// Rate-limit period (seconds) for general Oxyd computer BUI actions (unlock attempts, terminal commands, card swipes).
    /// </summary>
    public static readonly CVarDef<float> ComputerGeneralRateLimitPeriod =
        CVarDef.Create("computer.rate_limit_general_period", 2f, CVar.SERVERONLY);

    /// <summary>
    /// Maximum number of general Oxyd computer BUI actions allowed per period.
    /// </summary>
    public static readonly CVarDef<int> ComputerGeneralRateLimitCount =
        CVarDef.Create("computer.rate_limit_general_count", 25, CVar.SERVERONLY);

    /// <summary>
    /// Rate-limit period (seconds) for expensive computer scan/sync actions (NetNavigator probe, router refresh, crew monitor, record sync).
    /// </summary>
    public static readonly CVarDef<float> ComputerScanRateLimitPeriod =
        CVarDef.Create("computer.rate_limit_scan_period", 2f, CVar.SERVERONLY);

    /// <summary>
    /// Maximum number of expensive computer scan/sync actions allowed per period.
    /// </summary>
    public static readonly CVarDef<int> ComputerScanRateLimitCount =
        CVarDef.Create("computer.rate_limit_scan_count", 6, CVar.SERVERONLY);

    /// <summary>
    /// Rate-limit period (seconds) for entity-spawning or lifecycle-heavy computer actions (program launch/close, reboot, cash withdraw, file create, print).
    /// </summary>
    public static readonly CVarDef<float> ComputerEntityActionRateLimitPeriod =
        CVarDef.Create("computer.rate_limit_entity_period", 5f, CVar.SERVERONLY);

    /// <summary>
    /// Maximum number of entity-spawning or lifecycle-heavy computer actions allowed per period.
    /// </summary>
    public static readonly CVarDef<int> ComputerEntityActionRateLimitCount =
        CVarDef.Create("computer.rate_limit_entity_count", 12, CVar.SERVERONLY);

    /// <summary>
    /// Rate-limit period (seconds) for computer network transfer / packet emission actions.
    /// </summary>
    public static readonly CVarDef<float> ComputerNetworkTransferRateLimitPeriod =
        CVarDef.Create("computer.rate_limit_transfer_period", 5f, CVar.SERVERONLY);

    /// <summary>
    /// Maximum number of computer network transfer / packet emission actions allowed per period.
    /// </summary>
    public static readonly CVarDef<int> ComputerNetworkTransferRateLimitCount =
        CVarDef.Create("computer.rate_limit_transfer_count", 10, CVar.SERVERONLY);
}
