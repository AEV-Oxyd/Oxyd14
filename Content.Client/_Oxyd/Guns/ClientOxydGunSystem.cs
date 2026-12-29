using System.Linq;
using System.Numerics;
using Content.Client._Oxyd.Framework;
using Content.Client.DoAfter;
using Content.Client.Hands.Systems;
using Content.Client.Items;
using Content.Shared;
using Content.Shared._Oxyd.Framework.Collections;
using Content.Shared._Oxyd.Limbs;
using Content.Shared._Oxyd.OxydGunSystem;
using Content.Shared.ActionBlocker;
using Content.Shared.Containers.ItemSlots;
using Content.Shared.DoAfter;
using Content.Shared.EntityEffects.Effects;
using Content.Shared.Hands;
using Content.Shared.Interaction;
using Content.Shared.Interaction.Events;
using Content.Shared.Verbs;
using Robust.Client.GameObjects;
using Robust.Client.GameStates;
using Robust.Client.Player;
using Robust.Client.Timing;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Map;
using Robust.Shared.Network;
using Robust.Shared.Player;
using Robust.Shared.Serialization;
using Robust.Shared.Timing;
using Robust.Shared.Utility;


namespace Content.Client._Oxyd.OxydGunSystem;

/// <summary>
/// This handles...
/// </summary>
public sealed partial class ClientOxydGunSystem : SharedOxydGunSystem
{
    [Dependency] private IPlayerManager _playerManager = default!;
    [Dependency] private SpriteSystem _spriteSystem = default!;
    [Dependency] private IClientGameTiming _clientTiming = default!;

    private uint _nextClientProjectileId = 1;
    private readonly List<(EntityUid Gun, EntityUid Shooter, MapCoordinates ClickMap)> _deferredFires = new();

    /// <inheritdoc/>
    public override void Initialize()
    {
        base.Initialize();
        SubscribeLocalEvent<LocalPlayerAttachedEvent>(OnLocalPlayerAttached);
        SubscribeLocalEvent<LocalPlayerDetachedEvent>(OnLocalPlayerDetached);
        SubscribeLocalEvent<OxydHandheldGunComponent, SyncedEntityEventArgs<UsingMouseDownEvent>>(HandleHandheldGun);
        SubscribeLocalEvent<OxydHandheldGunComponent, ItemStatusCollectMessage>(onInventoryControlRequest);
        SubscribeLocalEvent<OxydGunComponent, GunAfterFireIndividualProjectileEvent>(afterFireIndividual);
        SubscribeLocalEvent<OxydHandheldGunComponent, GetVerbsEvent<InteractionVerb>>(OnGetInteractionVerbs);
        SubscribeLocalEvent<OxydHandheldGunComponent, GetInhandVisualsKeyEvent>(onGetInhandVisuals);
        SubscribeLocalEvent<OxydHandheldGunComponent, DroppedEvent>(onDrop);
        SubscribeNetworkEvent<SetGunChargeEvent>(onChargeSet);
        SubscribeNetworkEvent<GunCompareFired>(onCompare);
    }

    private void OnLocalPlayerAttached(LocalPlayerAttachedEvent args)
    {
        _deferredFires.Clear();
    }

    private void OnLocalPlayerDetached(LocalPlayerDetachedEvent args)
    {
        _deferredFires.Clear();
    }

    protected override NetEntity GetLocalGunActorNetEntity()
    {
        if (_playerManager.LocalEntity is { } local && !TerminatingOrDeleted(local))
            return GetNetEntity(local);
        return NetEntity.Invalid;
    }

    protected override GameTick GetRevolverExpiryReferenceTick()
    {
        return _clientTiming.LastRealTick != GameTick.Zero
            ? _clientTiming.LastRealTick
            : _gameTiming.CurTick;
    }

    protected override void OnRevolverPendingOpRecorded(EntityUid gun)
    {
        EnsureComp<ActiveClientRevolverOpsComponent>(gun);
    }

    private void UpdateActiveRevolverPendingOps()
    {
        var curTick = _gameTiming.CurTick;
        var expiryRefTick = GetRevolverExpiryReferenceTick();
        var maxTick = _gameTiming.IsFirstTimePredicted ? GameTick.MaxValue : curTick;
        var query = EntityQueryEnumerator<ActiveClientRevolverOpsComponent, OxydRevolvingChamberComponent>();
        while (query.MoveNext(out var uid, out _, out var rev))
        {
            for (var i = rev.PendingOps.Count - 1; i >= 0; i--)
            {
                if (expiryRefTick != GameTick.Zero &&
                    TickRollingDictionary<byte>.SignedTickDelta(rev.PendingOps[i].SourceTick, expiryRefTick) >
                    OxydPredContainerSystem.MaxPendingOpTicks)
                {
                    rev.PendingOps.RemoveAt(i);
                }
            }

            if (rev.PendingOps.Count > 0)
            {
                ReplayDueRevolverOps((uid, rev), maxTick);
            }
            else
            {
                RemCompDeferred<ActiveClientRevolverOpsComponent>(uid);
            }
        }
    }

    private uint AllocateClientProjectileIds(EntityUid gun, int count)
    {
        // Ensure newly allocated OpIds are always strictly greater than any existing LastAckedOpId for this
        // local actor (prevents immediate self-pruning after reconnect or entity re-attach).
        var localActor = GetLocalGunActorNetEntity();
        if (localActor != NetEntity.Invalid)
        {
            var maxAck = 0u;
            CollectMaxActorAck(gun, localActor, ref maxAck);

            if (TryComp<OxydMagazineChamberComponent>(gun, out var magChamber))
            {
                foreach (var data in magChamber.providers.Values)
                {
                    if (TryGetLoadedMagazine(gun, data, out var mag, out _))
                        CollectMaxActorAck(mag.Owner, localActor, ref maxAck);
                }
            }

            if (TryComp<OxydRevolvingChamberComponent>(gun, out var rev) &&
                rev.Ack.LastOpActor == localActor &&
                rev.Ack.LastAckedOpId > maxAck)
            {
                maxAck = rev.Ack.LastAckedOpId;
            }

            if (maxAck >= _nextClientProjectileId)
            {
                _nextClientProjectileId = maxAck;
                NextNonZeroId(ref _nextClientProjectileId);
            }
        }

        if (_nextClientProjectileId == 0)
            _nextClientProjectileId = 1;
        var first = _nextClientProjectileId;
        var advance = Math.Max(1, count);
        for (var i = 0; i < advance; i++)
            NextNonZeroId(ref _nextClientProjectileId);
        return first;
    }

    private void CollectMaxActorAck(EntityUid uid, NetEntity localActor, ref uint maxAck)
    {
        if (!TryComp<OxydPredContComponent>(uid, out var predCont))
            return;

        foreach (var cont in predCont.containers.Values)
        {
            if (cont.ack.LastOpActor == localActor && cont.ack.LastAckedOpId > maxAck)
                maxAck = cont.ack.LastAckedOpId;
        }
    }

    public void onGetInhandVisuals(Entity<OxydHandheldGunComponent> ent, ref GetInhandVisualsKeyEvent args)
    {
        if(TryComp<OxydMagazineChamberComponent>(ent, out var mag) && mag.MagInhands)
        {
            var firstProvider = mag.providers.Values.FirstOrDefault();
            if (firstProvider is not null && conts.GetContainer(ent, firstProvider.magstore, out var magCont) && magCont.contained.Any())
                args.suffix += "mag";
        }
    }

    public void onDrop(Entity<OxydHandheldGunComponent> ent, ref DroppedEvent args)
    {
        if (!TryComp<OxydGunComponent>(ent, out var gcomp))
            return;
        var frd = gcomp.selectedFiremodePrototype;
        if (frd.Active)
        {
#if DEBUG
            if (_debugGunLogging)
                Log.Debug($"Resetting thrown weapon");
#endif
            ResetFiremode(frd, (ent.Owner, gcomp), args.User);
        }
        else
        {
            //Log.Debug($"Thrown but not reset weapon");
        }
    }

    public void onChargeSet(SetGunChargeEvent ev)
    {
        var ent = GetEntity(ev.gun);
        if (TerminatingOrDeleted(ent))
            return;
        if(TryComp<OxydGunChargeupComponent>(ent, out var ccomp))
            ccomp.charge = ev.charge;
    }

    public void HandleUnjam(Entity<OxydHandheldGunComponent> ent, EntityUid user)
    {
        Log.Error($"Trying unjam");
        if (!TryComp<OxydGunComponent>(ent, out var gcomp))
            return;
        gcomp.jammed = false;


    }

    public void onCompare(GunCompareFired args)
    {
        var ent = GetEntity(args.target);
        if (TryComp<OxydGunComponent>(ent, out var gcomp))
        {
            if (gcomp.timesFired != args.firedCount)
            {
                Log.Fatal($"Mismatched fired count on {ent}!");
            }
        }
    }

    private void OnGetInteractionVerbs(Entity<OxydHandheldGunComponent> ent,ref GetVerbsEvent<InteractionVerb> args)
    {
        if (!args.CanAccess || !args.CanInteract || args.Hands == null)
            return;
        if (!TryComp<OxydGunComponent>(ent, out var gcomp))
            return;
        if (!gcomp.jammed)
            return;

        var user = args.User;

        args.Verbs.Add(new()
        {
            Act = () => HandleUnjam(ent, user),
            Message = "Unjam!",
            Text = "Unjam your weapon!",
        });
    }

    public void onInventoryControlRequest(Entity<OxydHandheldGunComponent> ent, ref ItemStatusCollectMessage args)
    {
        if (!TryComp<OxydGunComponent>(ent, out var gunComp))
            return;
        var adding = new BoxContainer()
        {
            HorizontalExpand = true,
            HorizontalAlignment = Control.HAlignment.Left
        };
        var firemodeSwitchButton = new TextureButton()
        {
            MinSize = new Vector2(32, 32),
            MaxSize = new Vector2(32, 32)
        };
        firemodeSwitchButton.TextureNormal = _spriteSystem.Frame0(gunComp.selectedFiremodePrototype.icon);
        firemodeSwitchButton.OnPressed += eventargs => HandleFiremodeSwitch(eventargs, ent);
        adding.AddChild(firemodeSwitchButton);
        if (gunComp.hasSafety)
        {
            var gunSafetyButton = new TextureButton()
            {
                TextureNormal = _spriteSystem.Frame0(getSafetySprite(gunComp.safety)),
                MinSize = new Vector2(32, 32),
                MaxSize = new Vector2(32, 32)
            };
            gunSafetyButton.OnPressed += eventargs => HandleSafetySwitch(eventargs, ent);
            adding.AddChild(gunSafetyButton);
        }

        args.Controls.Add(adding);
    }

    public void HandleFiremodeSwitch(BaseButton.ButtonEventArgs args, Entity<OxydHandheldGunComponent> gun)
    {
        if (!TryComp<OxydGunComponent>(gun, out var gcomp))
            return;
        var playerEnt = _playerManager.LocalSession!.AttachedEntity;
        if (playerEnt is null)
            return;
        if(!TryDoFiremodeSwitch((gun.Owner, gcomp), playerEnt.Value))
            return;
        var b = (TextureButton)args.Button;
        b.TextureNormal = _spriteSystem.Frame0(gcomp.selectedFiremodePrototype.icon);
        RaiseNetworkEvent(new FiremodeChangedEvent()
        {
            gun = GetNetEntity(gun.Owner),
            index = gcomp.selectedFiremodeIndex,
            switcher = GetNetEntity(playerEnt.Value)
        });
    }

    public void HandleSafetySwitch(BaseButton.ButtonEventArgs args, Entity<OxydHandheldGunComponent> gun)
    {
        if (!TryComp<OxydGunComponent>(gun, out var gcomp))
            return;
        var playerEnt = _playerManager.LocalSession!.AttachedEntity;
        if (playerEnt is null)
            return;
        if (!TryDoSafetySwitch((gun.Owner, gcomp), playerEnt.Value))
            return;
        var b = (TextureButton)args.Button;
        b.TextureNormal = _spriteSystem.Frame0(getSafetySprite(gcomp.safety));
        RaiseNetworkEvent(new GunSafetyChangedEvent()
        {
            gun = GetNetEntity(gun.Owner),
            switcher = GetNetEntity(playerEnt.Value),
            newState = gcomp.safety
        });
    }

    public void HandleHandheldGun(Entity<OxydHandheldGunComponent> obj, ref SyncedEntityEventArgs<UsingMouseDownEvent> args)
    {
        args.Register(0, (ev) =>
        {
            if (!_gameTiming.IsFirstTimePredicted)
                return false;
            if (ev.self.activeHeld != obj.Owner)
                return false;
            if (ev.self.clickCoords == EntityCoordinates.Invalid)
                return false;
            if (!ev.self.InViewport)
                return false;
            if (!TryComp<OxydGunComponent>(obj, out _))
            {
                Log.Error($"Tried to fire handheld gun without gun component {MetaData(obj).EntityName}");
                return false;
            }

            // Defer initial fire execution from GameLoop.Input into ClientOxydGunSystem.Update so all
            // same-tick Predicted inputs/events always execute before Optimistic gun ops both on first
            // execution and on PredictTicks() rollback replay.
            var clickMap = _transformSystem.ToMapCoordinates(ev.self.clickCoords);
            QueueDeferredFire(obj.Owner, ev.self.user, clickMap);
            return true;
        });
    }

    private void QueueDeferredFire(EntityUid gun, EntityUid shooter, MapCoordinates clickMap)
    {
        for (var i = 0; i < _deferredFires.Count; i++)
        {
            if (_deferredFires[i].Gun == gun && _deferredFires[i].Shooter == shooter)
            {
                _deferredFires[i] = (gun, shooter, clickMap);
                return;
            }
        }

        _deferredFires.Add((gun, shooter, clickMap));
    }

    public void DoInterpret(Entity<OxydGunComponent> gun, EntityUid shooter)
    {
        if (gun.Comp.jammed)
        {
            ResetFiremode(gun.Comp.selectedFiremodePrototype, gun, shooter);
            _audio.PlayEntity(getJammedSound(true), Filter.Local(), gun.Owner, true);
            return;
        }

        var firemode = gun.Comp.selectedFiremodePrototype;
        var simTime = GetSimTime();
        if (firemode.lastInterpret == simTime)
            return;
        if (!firemode.Active)
        {
            firemode.timeBudget = _gameTiming.TickPeriod;
            RaiseNetworkEvent(new ClientSideInterpretingFiremode()
            {
                gun = GetNetEntity(gun),
                clientsideStartingStep = firemode.currentStep,
                clientTick = _gameTiming.CurTick,
                mouseHeld = _mouseSys.mousedDown
            });
        }
        else
        {
            giveTickInterpTime(firemode);
            BroadcastMouseStatus(gun);
        }

        if (TryExecuteFiremodeCycle(firemode, gun, shooter) && !firemode.Active)
        {
            //Log.Error($"Sending end interpret at {_gameTiming.RealTime}");
            RaiseNetworkEvent(new ClientSideDoneInterpretingFiremode()
            {
                gun = GetNetEntity(gun),
                stoppedAt = firemode.currentStep,
                clientTick = _gameTiming.CurTick,
                mouseHeld = _mouseSys.mousedDown
            });
        }
    }

    public override List<Entity<OxydProjectileComponent>>? TryFireGunAt(Entity<OxydGunComponent> gun, EntityUid shooter,
        MapCoordinates targetCoordinates, MapCoordinates firingCoordinates, int shots,
        uint baseProjectileId = 0, OxydLimb targetLimb = OxydLimb.Chest, EntityUid? aimedEntity = null)
    {
        if (!_gameTiming.IsFirstTimePredicted)
            return null;
        if (!preFireChecks(gun))
            return null;
        return base.TryFireGunAt(gun, shooter, targetCoordinates, firingCoordinates, shots, baseProjectileId, targetLimb, aimedEntity);
    }

    public override void Update(float frameTime)
    {
        if (!_gameTiming.ApplyingState)
            UpdateActiveRevolverPendingOps();
        if (!_gameTiming.IsFirstTimePredicted)
            return;
        base.Update(frameTime);

        if (_deferredFires.Count > 0)
        {
            for (var i = 0; i < _deferredFires.Count; i++)
            {
                var (gunUid, shooter, clickMap) = _deferredFires[i];
                if (TerminatingOrDeleted(gunUid) || EntityManager.IsQueuedForDeletion(gunUid))
                    continue;
                if (TerminatingOrDeleted(shooter) || EntityManager.IsQueuedForDeletion(shooter))
                    continue;
                if (!TryComp<OxydGunComponent>(gunUid, out var gunComp))
                    continue;

                if (clickMap.MapId != MapId.Nullspace)
                {
                    var mouseData = EnsureComp<OxydMouseDataComponent>(shooter);
                    mouseData.mouseMap = clickMap;
                }

                DoInterpret((gunUid, gunComp), shooter);
            }

            _deferredFires.Clear();
        }

        var simTime = GetSimTime();
        var query = EntityQuery<OxydActiveFiremodeUpdatingComponent>();
        foreach (var active in query)
        {
            if (active.shooter is not null && active.gun.Comp.selectedFiremodePrototype.lastInterpret < simTime)
            {
                DoInterpret(active.gun, active.shooter.Value);
            }
        }
        foreach (var ent in checkActive)
        {
            if (ent.gun.Comp.keepUpdating)
            {
                if (HasComp<OxydActiveFiremodeUpdatingComponent>(ent.gun))
                    continue;
                var c = EnsureComp<OxydActiveFiremodeUpdatingComponent>(ent.gun);
                c.gun = ent.gun;
                c.FiremodePrototype = ent.firemode;
                c.shooter = ent.shooter;
            }
            else
            {
                if (!HasComp<OxydActiveFiremodeUpdatingComponent>(ent.gun))
                    continue;
                RemComp<OxydActiveFiremodeUpdatingComponent>(ent.gun);
            }
        }
        checkActive.Clear();
        visualUpdate();


    }
}
