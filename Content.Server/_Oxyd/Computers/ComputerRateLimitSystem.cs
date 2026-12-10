using Content.Server.Players.RateLimiting;
using Content.Shared.CCVar;
using Content.Shared.Players.RateLimiting;
using Robust.Shared.Enums;
using Robust.Shared.Player;

namespace Content.Server._Oxyd.Computers;

/// <summary>
/// Centralizes SS14 <see cref="PlayerRateLimitManager"/> buckets and server-side input clamping
/// for all Oxyd computer BUI and network event handlers.
/// </summary>
public sealed partial class ComputerRateLimitSystem : EntitySystem
{
    [Dependency] private PlayerRateLimitManager _rateLimit = default!;

    [Dependency] private EntityQuery<ActorComponent> _actorQuery = default!;

    public const string KeyGeneral = "OxydComputerGeneral";
    public const string KeyScan = "OxydComputerScan";
    public const string KeyEntityAction = "OxydComputerEntityAction";
    public const string KeyNetworkTransfer = "OxydComputerNetworkTransfer";

    public override void Initialize()
    {
        base.Initialize();

        _rateLimit.Register(
            KeyGeneral,
            new RateLimitRegistration(
                CCVars.ComputerGeneralRateLimitPeriod,
                CCVars.ComputerGeneralRateLimitCount,
                null));

        _rateLimit.Register(
            KeyScan,
            new RateLimitRegistration(
                CCVars.ComputerScanRateLimitPeriod,
                CCVars.ComputerScanRateLimitCount,
                null));

        _rateLimit.Register(
            KeyEntityAction,
            new RateLimitRegistration(
                CCVars.ComputerEntityActionRateLimitPeriod,
                CCVars.ComputerEntityActionRateLimitCount,
                null));

        _rateLimit.Register(
            KeyNetworkTransfer,
            new RateLimitRegistration(
                CCVars.ComputerNetworkTransferRateLimitPeriod,
                CCVars.ComputerNetworkTransferRateLimitCount,
                null));
    }

    /// <summary>
    /// Counts an action against the player's rate limit bucket.
    /// Returns false if the player has exceeded the limit and the action should be dropped.
    /// Non-player actors (e.g. integration tests or automated entities) are always allowed.
    /// </summary>
    public bool TryConsume(EntityUid actor, string key)
    {
        if (!_actorQuery.TryComp(actor, out var actorComp))
            return true;

        return TryConsume(actorComp.PlayerSession, key);
    }

    /// <summary>
    /// Counts an action against the given session's rate limit bucket.
    /// Returns false if the session has exceeded the limit and the action should be dropped.
    /// </summary>
    public bool TryConsume(ICommonSession? session, string key)
    {
        if (session == null || session.Status == SessionStatus.Disconnected)
            return true;

        return _rateLimit.CountAction(session, key) == RateLimitStatus.Allowed;
    }

    public static string Clamp(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;

        return value.Length <= maxLength ? value : value[..maxLength];
    }

    public static string? ClampNullable(string? value, int maxLength)
    {
        if (value == null)
            return null;

        return value.Length <= maxLength ? value : value[..maxLength];
    }
}
