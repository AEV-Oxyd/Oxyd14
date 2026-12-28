using Content.Server.Atmos.Components;
using Content.Server.Atmos.EntitySystems;
using Content.Shared._Oxyd.ZLevels.Movement;
using Content.Shared.Atmos.Components;
using Content.Shared.Ghost.Components;
using Content.Shared.Movement.Components;
using Content.Shared.Throwing;
using Robust.Shared.Random;

namespace Content.Server._Oxyd.ZLevels.Movement;

/// <summary>
/// Server-side hooks for <see cref="SharedZMovementSystem"/> handling ghost Z-level forwarding,
/// authoritative jetpack gas consumption, and randomized unroofed zero-G boost tumbling.
/// </summary>
public sealed partial class ServerZMovementSystem : SharedZMovementSystem
{
    [Dependency] private GasTankSystem _gasTank = default!;
    [Dependency] private ThrowingSystem _throwing = default!;
    [Dependency] private IRobustRandom _random = default!;

    private EntityQuery<GasTankComponent> _gasTankQuery;

    private const float JetpackZMoveGasMultiplier = 3f;
    private const float UnroofedBoostThrowDistance = 4.5f;
    private const float UnroofedBoostThrowSpeed = 5.0f;

    public override void Initialize()
    {
        base.Initialize();

        _gasTankQuery = GetEntityQuery<GasTankComponent>();
    }

    protected override bool TryForwardGhostZMove(EntityUid entity, int deltaZ)
    {
        if (deltaZ > 0)
        {
            var upEv = new GhostZUpActionEvent();
            RaiseLocalEvent(entity, upEv);
        }
        else
        {
            var downEv = new GhostZDownActionEvent();
            RaiseLocalEvent(entity, downEv);
        }

        return true;
    }

    protected override bool TryGetAndConsumeJetpack(EntityUid user, out EntityUid jetpackUid)
    {
        jetpackUid = EntityUid.Invalid;

        // Fast path: actively enabled jetpack
        if (JetpackUserQuery.TryComp(user, out var jpUser) &&
            !TerminatingOrDeleted(jpUser.Jetpack) &&
            JetpackQuery.TryComp(jpUser.Jetpack, out var activeJp))
        {
            _gasTankQuery.TryComp(jpUser.Jetpack, out var gasTank);
            if (gasTank == null || activeJp.MoleUsage <= 0f || gasTank.Air.TotalMoles >= activeJp.MoleUsage)
            {
                jetpackUid = jpUser.Jetpack;
                if (gasTank != null && activeJp.MoleUsage > 0f)
                    _gasTank.RemoveAir((jetpackUid, gasTank), activeJp.MoleUsage * JetpackZMoveGasMultiplier);
                return true;
            }
        }

        // Secondary path: non-gravity grid where vanilla ToggleJetpack blocks activation on GravityComponent grids,
        // still allow wearing/holding a fueled jetpack to climb up/down in zero-G!
        foreach (var item in Inventory.GetHandOrInventoryEntities(user))
        {
            if (!JetpackQuery.TryComp(item, out var jp))
                continue;

            _gasTankQuery.TryComp(item, out var tank);
            if (tank == null || jp.MoleUsage <= 0f || tank.Air.TotalMoles >= jp.MoleUsage)
            {
                jetpackUid = item;
                if (tank != null && jp.MoleUsage > 0f)
                    _gasTank.RemoveAir((jetpackUid, tank), jp.MoleUsage * JetpackZMoveGasMultiplier);
                return true;
            }
        }

        return false;
    }

    protected override void OnUnroofedZeroGBoost(EntityUid user)
    {
        var randomDir = _random.NextAngle().ToVec();
        _throwing.TryThrow(
            user,
            randomDir * UnroofedBoostThrowDistance,
            baseThrowSpeed: UnroofedBoostThrowSpeed,
            playSound: false,
            recoil: false);
    }
}
