using System.Numerics;
using Content.Client._Oxyd.Framework;
using Content.Client._Oxyd.Limbs;
using Content.Shared._Oxyd.Limbs;
using Content.Shared._Oxyd.OxydGunSystem;
using Content.Shared.Popups;
using Robust.Shared.Map;

namespace Content.Client._Oxyd.OxydGunSystem;

public sealed partial class ClientOxydGunSystem
{
    [Dependency] private OxydMouseHandlingSystem _mouseSys = default!;
    [Dependency] private ClientLimbTargetSystem _limbTarget = default!;
    [Dependency] private ClientOxydProjectileSystem _clientProjectiles = default!;
    [Dependency] private SharedPopupSystem _popup = default!;

    public void BroadcastMouseStatus(Entity<OxydGunComponent> gun)
    {
        // dont spam to overwhelm.
        //if (_gameTiming.RealTime - lastBroadcast < _gameTiming.TickPeriod * 2)
        //    return;
#if DEBUG
        if (_debugGunLogging)
            Log.Debug($"#55 Sending mouse data at {_gameTiming.RealTime}, with held {_mouseSys.mousedDown}");
#endif
        RaiseNetworkEvent(new FiremodeMouseStatus()
        {
            clientTick = _gameTiming.CurTick,
            gun = GetNetEntity(gun.Owner),
            held = _mouseSys.mousedDown,
            fromStep = gun.Comp.selectedFiremodePrototype.currentStep
        });
    }
    public override bool InterpretStep(
        GunFiremodePrototype firemodePrototype,
        OxydGunEffect effect,
        Entity<OxydGunComponent> gun,
        EntityUid? shooter)
    {
        if (gun.Comp.jammed)
        {
            ResetFiremode(firemodePrototype, gun, shooter);
            return false;
        }

        //Log.Debug($"Interpreting {effect} at {_gameTiming.CurTick},   real {DateTime.UtcNow.ToString("HH:mm:ss.fffffff")}");
        //Log.Debug($"Interpreting effect of type {effect}");
        switch (effect)
        {
            case GunEffectCheckHandheld e:
                return InterpretStep(firemodePrototype, e, gun, shooter);

            case GunEffectCheckCuffed e:
                return InterpretStep(firemodePrototype, e, gun, shooter);

            case GunEffectCheckConscious e:
                return InterpretStep(firemodePrototype, e, gun, shooter);

            case GunEffectCheckWielded e:
                return InterpretStep(firemodePrototype, e, gun, shooter);

            case GunEffectWait e:
                return InterpretStep(firemodePrototype, e, gun, shooter);

            case GunEffectTryFireGunDirection e:
                return InterpretStep(firemodePrototype, e, gun, shooter);

            case GunEffectTryFireMouseDirection e:
                return InterpretStep(firemodePrototype, e, gun, shooter);

            case GunEffectRepeat e:
                return InterpretStep(firemodePrototype, e, gun, shooter);

            case GunEffectRepeatMouseHeld e:
                return InterpretStep(firemodePrototype, e, gun, shooter);

            case GunEffectCheckAmmo e:
                return InterpretStep(firemodePrototype, e, gun, shooter);

            case GunEffectCheckCharge e:
                return InterpretStep(firemodePrototype, e, gun, shooter);

            case GunEffectModifyCharge e:
                return InterpretStep(firemodePrototype, e, gun, shooter);

            case GunEffectResetCharge e:
                return InterpretStep(firemodePrototype, e, gun, shooter);
            case GunEffectStop e:
                return InterpretStep(firemodePrototype, e, gun, shooter);

            default:
                throw new ArgumentOutOfRangeException(nameof(effect), $"Unknown OxydGunEffect type: {effect.GetType().Name}");
        }
    }
    public bool InterpretStep(GunFiremodePrototype firemodePrototype, GunEffectTryFireMouseDirection effect, Entity<OxydGunComponent> gun, EntityUid? shooter)
    {
        if (shooter is null)
        {
            ResetFiremode(firemodePrototype, gun, shooter);
            return false;
        }
        if(!TryComp<OxydMouseDataComponent>(shooter.Value, out var mouseData))
        {
            ResetFiremode(firemodePrototype, gun, shooter);
            return false;
        }

        MapCoordinates shootingPos = _transformSystem.GetMapCoordinates(gun);
        if (TryComp<OxydHandheldGunComponent>(gun, out var handheld))
        {
            shootingPos = resolveFiringPosition((gun.Owner, handheld), mouseData.mouseMap, shooter.Value);
        }


        if (!_limbTarget.TryGetSingleOtherTarget(out var targetLimb))
        {
            _popup.PopupClient("Bullets can only target a single limb!", shooter.Value, PopupType.Small);
            ResetFiremode(firemodePrototype, gun, shooter);
            return false;
        }

        // Resolve optional directly clicked entity (only if close to the clicked coordinates so stale clicks don't trigger prone-snap)
        EntityUid? aimedEntity = null;
        if (mouseData.lastClicked.Valid &&
            !TerminatingOrDeleted(mouseData.lastClicked) &&
            TryComp(mouseData.lastClicked, out TransformComponent? clickedXform) &&
            clickedXform.MapID == mouseData.mouseMap.MapId &&
            Vector2.Distance(_transformSystem.GetWorldPosition(clickedXform), mouseData.mouseMap.Position) <= 0.85f)
        {
            aimedEntity = mouseData.lastClicked;
        }

        // Allocate per-client monotonic projectile IDs BEFORE firing so container opIds and projectile IDs align.
        var firstProjId = AllocateClientProjectileIds(gun.Owner, effect.shots);
        var returnedList = TryFireGunAt(gun, shooter.Value, mouseData.mouseMap, shootingPos, effect.shots, firstProjId, targetLimb, aimedEntity);
        if (returnedList is null || returnedList.Count == 0)
        {
#if DEBUG
            if (_debugGunLogging)
                Log.Debug($"Fail la fire mouse direction");
#endif
            ResetFiremode(firemodePrototype, gun, shooter);
            return false;
        }

        _charge.applyMultiplier(returnedList, _charge.getMultiplier(gun.Owner));

        List<ClientHitClaimEntry>? immediateClaims = null;
        for (var i = 0; i < returnedList.Count; i++)
        {
            var proj = returnedList[i];
            if (HasComp<OxydHitscanProjectileComponent>(proj.Owner))
            {
                immediateClaims ??= new List<ClientHitClaimEntry>();
                _clientProjectiles.CollectImmediateHitscanClaims(proj, immediateClaims);
            }
        }

        RaiseNetworkEvent(new FiremodeClientsideFiredEvent()
        {
            gun = GetNetEntity(gun),
            shotFrom = GetNetCoordinates(_transformSystem.ToCoordinates(shootingPos)),
            aimedPosition = GetNetCoordinates(_transformSystem.ToCoordinates(mouseData.mouseMap)),
            firemodeStep = firemodePrototype.currentStep,
            clientTick = _gameTiming.CurTick,
            firstProjectileId = firstProjId,
            targetLimb = targetLimb,
            AimedEntity = aimedEntity is { } ae ? GetNetEntity(ae) : null,
            ImmediateHitscanClaims = immediateClaims,
        });

        return true;

    }


    public bool InterpretStep(GunFiremodePrototype firemodePrototype,
        GunEffectRepeatMouseHeld effect,
        Entity<OxydGunComponent> gun,
        EntityUid? shooter)
    {
        if (shooter is null)
        {
            ResetFiremode(firemodePrototype, gun, shooter);
            return false;
        }
        if (_mouseSys.mousedDown)
        {
            firemodePrototype.currentStep -= effect.stepBack;
        }
        return true;
    }



}
