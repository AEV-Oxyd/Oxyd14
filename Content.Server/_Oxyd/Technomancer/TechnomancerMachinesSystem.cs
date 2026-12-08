using Content.Server.Power.Components;
using Content.Shared._Oxyd.Technomancer.Components;
using Content.Shared.DeviceLinking;
using Content.Shared.DeviceLinking.Components;
using Content.Shared.DeviceLinking.Systems;
using Content.Shared.Emag.Components;
using Content.Shared.Mobs.Components;
using Content.Shared.Physics;
using Content.Shared.Projectiles;
using Content.Shared.Silicons.Borgs.Components;
using Robust.Server.GameObjects;
using Robust.Shared.Maths;
using Robust.Shared.Physics.Collision.Shapes;
using Robust.Shared.Physics.Events;
using Robust.Shared.Physics.Systems;
using Robust.Shared.Prototypes;
using Robust.Shared.Random;
using Robust.Shared.Timing;

namespace Content.Server._Oxyd.Technomancer;

/// <summary>
/// Server systems for Technomancer machines:
/// pulsar console + bridge + fuel tank (CEV-Eris code/modules/pulsar_engine),
/// ship shield generator (shield_generators/shield_generator.dm), and the
/// breaker box (machinery/power/breakerbox.dm). Eris procs are cited inline.
/// </summary>
public sealed partial class TechnomancerMachinesSystem : EntitySystem
{
    [Dependency] private IRobustRandom _rand = default!;
    [Dependency] private IGameTiming _timing = default!;
    [Dependency] private UserInterfaceSystem _ui = default!;
    [Dependency] private FixtureSystem _fixtures = default!;
    [Dependency] private DeviceLinkSystem _deviceLink = default!;
    [Dependency] private EntityLookupSystem _lookup = default!;

    private static readonly ProtoId<SourcePortPrototype> PulsarConsolePort = "OxydPulsarConsole";
    private static readonly ProtoId<SinkPortPrototype> PulsarBridgePort = "OxydPulsarBridge";

    private TimeSpan _nextUpdate = TimeSpan.Zero;

    public override void Update(float frameTime)
    {
        base.Update(frameTime);
        var now = _timing.CurTime;
        if (now < _nextUpdate)
            return;

        _nextUpdate = now + TimeSpan.FromSeconds(1);
        const float dt = 1f;

        // Pulsar orbit decay ticks on active consoles.
        var pulsars = EntityQueryEnumerator<OxydPulsarComponent>();
        while (pulsars.MoveNext(out var pu, out var c))
        {
            // Eris: orbit decayed → satellite drifts off beam and power drops.
            c.OrbitDecaySeconds = Math.Max(0f, c.OrbitDecaySeconds - dt);
            if (c.OrbitDecaySeconds <= 0f)
            {
                RegenBeams(pu, c);
                c.OrbitDecaySeconds = 900f;
            }
        }

        // Active pulsar bridges (connected or cooling down).
        var bridgeQuery = EntityQueryEnumerator<OxydActivePulsarBridgeComponent, OxydPulsarBridgeComponent>();
        while (bridgeQuery.MoveNext(out var uid, out _, out var bridge))
        {
            bridge.ReconnectCooldown = Math.Max(0f, bridge.ReconnectCooldown - dt);
            var console = ResolveLinkedPulsar(uid, bridge);
            var target = 0f;
            if (console != null && bridge.Connected)
            {
                var eff = EffectivePower(console.Value.Comp, out _);
                target = console.Value.Comp.MaxPowerWatts * eff;
            }

            bridge.InjectedWatts = bridge.Connected ? target : 0f;
            if (TryComp<PowerNetworkBatteryComponent>(uid, out var pnb))
                pnb.MaxSupply = bridge.InjectedWatts;

            if (!bridge.Connected && bridge.ReconnectCooldown <= 0f)
                RemCompDeferred<OxydActivePulsarBridgeComponent>(uid);
        }

        // Active (running) ship shield generators.
        var shieldQuery = EntityQueryEnumerator<OxydActiveShipShieldComponent, OxydShipShieldComponent>();
        while (shieldQuery.MoveNext(out var uid, out _, out var shield))
        {
            if (!shield.IsRunning)
            {
                if (TryComp<ApcPowerReceiverComponent>(uid, out var stoppedRec) && stoppedRec.Load != 0f)
                    stoppedRec.Load = 0f;
                RemCompDeferred<OxydActiveShipShieldComponent>(uid);
                continue;
            }

            var upkeepWatts = ComputeUpkeepWatts(shield);
            if (TryComp<ApcPowerReceiverComponent>(uid, out var rec))
            {
                // Floor the draw so an empty (0 integrity) shield still needs a live grid.
                rec.Load = Math.Max(upkeepWatts, shield.UpkeepWattsPerUnit);
                if (rec.Powered)
                    shield.Integrity = Math.Min(shield.Capacity, shield.Integrity + 2f);
            }
            else
            {
                shield.Integrity = Math.Min(shield.Capacity, shield.Integrity + 2f);
            }

            Dirty(uid, shield);
        }

        // Push UI states ONLY for Technomancer machines with an open BUI.
        var openUiQuery = EntityQueryEnumerator<OxydActiveTechnomancerUiComponent>();
        while (openUiQuery.MoveNext(out var uid, out _))
        {
            var anyOpen = false;
            if (TryComp<OxydShipShieldComponent>(uid, out var sh) && _ui.IsUiOpen(uid, OxydShieldUiKey.Key))
            {
                anyOpen = true;
                PushShieldState((uid, sh));
            }

            if (TryComp<OxydPulsarComponent>(uid, out var ps) && _ui.IsUiOpen(uid, OxydPulsarUiKey.Key))
            {
                anyOpen = true;
                PushPulsarState(uid, ps);
            }

            if (TryComp<OxydPulsarBridgeComponent>(uid, out var br) && _ui.IsUiOpen(uid, OxydPulsarBridgeUiKey.Key))
            {
                anyOpen = true;
                PushBridgeState(uid, br);
            }

            if (TryComp<OxydBreakerBoxComponent>(uid, out var bk) && _ui.IsUiOpen(uid, OxydBreakerUiKey.Key))
            {
                anyOpen = true;
                PushBreakerState(uid, bk);
            }

            if (!anyOpen)
                RemCompDeferred<OxydActiveTechnomancerUiComponent>(uid);
        }
    }

    // --- Pulsar console (Eris: pulsar_consoles.dm interactions) ---

    [SubscribeLocalEvent]
    private void OnPulsarInit(Entity<OxydPulsarComponent> ent, ref MapInitEvent args)
    {
        if (ent.Comp.Beams.Count == 0)
            RegenBeams(ent.Owner, ent.Comp);
        AutoLinkNearbyBridges(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnPulsarUiOpened(Entity<OxydPulsarComponent> ent, ref BoundUIOpenedEvent args)
    {
        EnsureComp<OxydActiveTechnomancerUiComponent>(ent.Owner);
        PushPulsarState(ent.Owner, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnPulsarUiClosed(Entity<OxydPulsarComponent> ent, ref BoundUIClosedEvent args)
    {
        if (!_ui.IsUiOpen(ent.Owner, OxydPulsarUiKey.Key))
            RemComp<OxydActiveTechnomancerUiComponent>(ent.Owner);
    }

    private void RegenBeams(EntityUid uid, OxydPulsarComponent comp)
    {
        // Eris ship effect re-rolls beam origin points on the PULSAR grid.
        comp.Beams.Clear();
        var n = _rand.Next(1, 3);
        for (var i = 0; i < n; i++)
            comp.Beams.Add(new Vector2i(_rand.Next(comp.GridSize), _rand.Next(comp.GridSize)));
        Dirty(uid, comp);
    }

    [SubscribeLocalEvent]
    private void OnPulsarMove(Entity<OxydPulsarComponent> ent, ref OxydPulsarMoveMessage msg)
    {
        var c = ent.Comp;
        if (c.Fuel <= 0)
            return;
        // One tile per move; the client picks the direction, not the distance.
        if (msg.Dir == Vector2i.Zero || Math.Abs(msg.Dir.X) > 1 || Math.Abs(msg.Dir.Y) > 1)
            return;
        var newPos = c.SatellitePos + msg.Dir;
        if (newPos.X < 0 || newPos.Y < 0 || newPos.X >= c.GridSize || newPos.Y >= c.GridSize)
            return;
        // Eris: each move consumes thrust_cost fuel and resets the orbit decay.
        c.SatellitePos = newPos;
        c.Fuel = Math.Max(0, c.Fuel - c.FuelPerMove);
        c.OrbitDecaySeconds = 900f;
        Dirty(ent, c);
        if (_ui.IsUiOpen(ent.Owner, OxydPulsarUiKey.Key))
            PushPulsarState(ent.Owner, c);
    }

    [SubscribeLocalEvent]
    private void OnPulsarShield(Entity<OxydPulsarComponent> ent, ref OxydPulsarShieldMessage msg)
    {
        ent.Comp.ShieldPower = Math.Clamp(msg.Pct, 0, 100);
        Dirty(ent, ent.Comp);
        if (_ui.IsUiOpen(ent.Owner, OxydPulsarUiKey.Key))
            PushPulsarState(ent.Owner, ent.Comp);
    }

    private float EffectivePower(OxydPulsarComponent c, out float shieldNeeded)
    {
        // produced * (1 - shield_power * shield_cost) — Eris console math.
        var produced = OxydPulsarMath.ProducedFraction(c.SatellitePos, c.Beams, c.GridSize);
        shieldNeeded = c.ShieldCost * c.ShieldPower / 100f;
        return produced * (1f - shieldNeeded);
    }

    private void PushPulsarState(EntityUid uid, OxydPulsarComponent c)
    {
        var eff = EffectivePower(c, out var need);
        _ui.SetUiState(uid, OxydPulsarUiKey.Key, new OxydPulsarState
        {
            ProducedFraction = OxydPulsarMath.ProducedFraction(c.SatellitePos, c.Beams, c.GridSize),
            Fuel = c.Fuel,
            FuelPerMove = c.FuelPerMove,
            ShieldPower = c.ShieldPower,
            ShieldNeededPct = need * 100f,
            EffectiveFraction = eff,
            OrbitDecaySeconds = c.OrbitDecaySeconds,
            SatellitePos = c.SatellitePos,
            Beams = new List<Vector2i>(c.Beams),
            GridSize = c.GridSize,
        });
    }

    // --- Power bridge (Eris: disconnect/reconnect + RECONNECT_CD, linked via DeviceLinkSystem) ---

    [SubscribeLocalEvent]
    private void OnBridgeInit(Entity<OxydPulsarBridgeComponent> ent, ref MapInitEvent args)
    {
        AutoLinkNearbyConsole(ent.Owner);
        if (ent.Comp.Connected || ent.Comp.ReconnectCooldown > 0f)
            EnsureComp<OxydActivePulsarBridgeComponent>(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnBridgeUiOpened(Entity<OxydPulsarBridgeComponent> ent, ref BoundUIOpenedEvent args)
    {
        EnsureComp<OxydActiveTechnomancerUiComponent>(ent.Owner);
        PushBridgeState(ent.Owner, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnBridgeUiClosed(Entity<OxydPulsarBridgeComponent> ent, ref BoundUIClosedEvent args)
    {
        if (!_ui.IsUiOpen(ent.Owner, OxydPulsarBridgeUiKey.Key))
            RemComp<OxydActiveTechnomancerUiComponent>(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnBridgeToggle(Entity<OxydPulsarBridgeComponent> ent, ref OxydPulsarBridgeToggleMessage msg)
    {
        var c = ent.Comp;
        if (c.Connected)
        {
            c.Connected = false;
            c.ReconnectCooldown = c.ReconnectCooldownMax;
            c.InjectedWatts = 0f;
            if (TryComp<PowerNetworkBatteryComponent>(ent.Owner, out var pnb))
                pnb.MaxSupply = 0f;
            EnsureComp<OxydActivePulsarBridgeComponent>(ent.Owner);
        }
        else if (c.ReconnectCooldown <= 0f)
        {
            c.Connected = true;
            EnsureComp<OxydActivePulsarBridgeComponent>(ent.Owner);
        }

        Dirty(ent, c);
        if (_ui.IsUiOpen(ent.Owner, OxydPulsarBridgeUiKey.Key))
            PushBridgeState(ent.Owner, c);
    }

    private void AutoLinkNearbyBridges(EntityUid console)
    {
        if (!TryComp<DeviceLinkSourceComponent>(console, out var source))
            return;

        foreach (var bridge in _lookup.GetEntitiesInRange<OxydPulsarBridgeComponent>(Transform(console).Coordinates, source.Range))
        {
            if (ResolveLinkedPulsar(bridge.Owner, bridge.Comp) != null)
                continue;
            _deviceLink.SaveLinks(null, console, bridge.Owner, [new DeviceLink(PulsarConsolePort, PulsarBridgePort)]);
            bridge.Comp.Console = console;
        }
    }

    private void AutoLinkNearbyConsole(EntityUid bridge)
    {
        var query = EntityQueryEnumerator<OxydPulsarComponent, DeviceLinkSourceComponent>();
        while (query.MoveNext(out var console, out _, out var source))
        {
            if (Transform(console).MapID != Transform(bridge).MapID)
                continue;

            var delta = Transform(console).Coordinates.TryDistance(EntityManager, Transform(bridge).Coordinates, out var dist);
            if (!delta || dist > source.Range)
                continue;

            _deviceLink.SaveLinks(null, console, bridge, [new DeviceLink(PulsarConsolePort, PulsarBridgePort)]);
            if (TryComp<OxydPulsarBridgeComponent>(bridge, out var brComp))
                brComp.Console = console;
            return;
        }
    }

    private Entity<OxydPulsarComponent>? ResolveLinkedPulsar(EntityUid bridgeUid, OxydPulsarBridgeComponent bridge)
    {
        if (bridge.Console is { } cached && Exists(cached) && TryComp<OxydPulsarComponent>(cached, out var cachedComp))
        {
            if (_deviceLink.GetLinkedSinks(cached, PulsarConsolePort).Contains(bridgeUid))
                return (cached, cachedComp);
        }

        var query = EntityQueryEnumerator<OxydPulsarComponent, DeviceLinkSourceComponent>();
        while (query.MoveNext(out var consoleUid, out var pulsarComp, out _))
        {
            if (_deviceLink.GetLinkedSinks(consoleUid, PulsarConsolePort).Contains(bridgeUid))
            {
                bridge.Console = consoleUid;
                return (consoleUid, pulsarComp);
            }
        }

        bridge.Console = null;
        return null;
    }

    private void PushBridgeState(EntityUid uid, OxydPulsarBridgeComponent bridge)
    {
        var hasConsole = ResolveLinkedPulsar(uid, bridge) != null;
        _ui.SetUiState(uid, OxydPulsarBridgeUiKey.Key, new OxydPulsarBridgeState
        {
            Connected = bridge.Connected,
            InjectedWatts = bridge.InjectedWatts,
            ReconnectCooldown = bridge.ReconnectCooldown,
            HasConsole = hasConsole,
        });
    }

    // --- Shield generator (Eris: idle_power/update_upkeep equivalents) ---

    [SubscribeLocalEvent]
    private void OnShieldInit(Entity<OxydShipShieldComponent> ent, ref MapInitEvent args)
    {
        if (ent.Comp.IsRunning)
            EnsureComp<OxydActiveShipShieldComponent>(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnShieldUiOpened(Entity<OxydShipShieldComponent> ent, ref BoundUIOpenedEvent args)
    {
        EnsureComp<OxydActiveTechnomancerUiComponent>(ent.Owner);
        PushShieldState(ent);
    }

    [SubscribeLocalEvent]
    private void OnShieldUiClosed(Entity<OxydShipShieldComponent> ent, ref BoundUIClosedEvent args)
    {
        if (!_ui.IsUiOpen(ent.Owner, OxydShieldUiKey.Key))
            RemComp<OxydActiveTechnomancerUiComponent>(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnShieldToggle(Entity<OxydShipShieldComponent> ent, ref OxydShieldToggleMessage msg)
    {
        ent.Comp.IsRunning = !ent.Comp.IsRunning;
        if (ent.Comp.IsRunning && ent.Comp.Integrity <= 0)
            ent.Comp.IsRunning = false;
        SyncShieldActive(ent);
        Dirty(ent, ent.Comp);
        RefreshShieldField(ent);
        PushShieldState(ent);
    }

    [SubscribeLocalEvent]
    private void OnShieldPreventCollide(Entity<OxydShipShieldComponent> ent, ref PreventCollideEvent args)
    {
        if ((args.OurFixture.CollisionLayer & (int) CollisionGroup.BulletImpassable) == 0)
            return;

        if (!ShieldBlocks(ent.Comp, args.OtherEntity))
            args.Cancelled = true;
    }

    [SubscribeLocalEvent]
    private void OnShieldCollide(Entity<OxydShipShieldComponent> ent, ref StartCollideEvent args)
    {
        if (args.OurFixtureId != "shield" || !HasComp<ProjectileComponent>(args.OtherEntity))
            return;

        ent.Comp.Integrity = Math.Max(0f, ent.Comp.Integrity - 40f);
        if (ent.Comp.Integrity <= 0f)
            ent.Comp.IsRunning = false;

        SyncShieldActive(ent);
        Dirty(ent, ent.Comp);
        RefreshShieldField(ent);
        PushShieldState(ent);
    }

    private void SyncShieldActive(Entity<OxydShipShieldComponent> ent)
    {
        if (ent.Comp.IsRunning)
        {
            EnsureComp<OxydActiveShipShieldComponent>(ent.Owner);
        }
        else
        {
            RemComp<OxydActiveShipShieldComponent>(ent.Owner);
            if (TryComp<ApcPowerReceiverComponent>(ent.Owner, out var rec) && rec.Load != 0f)
                rec.Load = 0f;
        }
    }

    private float ComputeUpkeepWatts(OxydShipShieldComponent shield)
    {
        var mult = 1f;
        foreach (var m in shield.EnabledModes)
        {
            foreach (var def in OxydShieldModes.All)
            {
                if (def.Id == m)
                    mult *= def.Mult;
            }
        }

        var upkeepWatts = shield.UpkeepWattsPerUnit * shield.Integrity * mult;
        if (shield.InputCap > 0f)
            upkeepWatts = Math.Min(upkeepWatts, shield.InputCap * 1000f);
        return upkeepWatts;
    }

    private bool ShieldBlocks(OxydShipShieldComponent shield, EntityUid other)
    {
        if (!shield.IsRunning || shield.Integrity <= 0f)
            return false;

        if (HasComp<ProjectileComponent>(other))
            return shield.EnabledModes.Contains("hyperkinetic");

        if (HasComp<BorgChassisComponent>(other))
            return shield.EnabledModes.Contains("silicons");

        if (HasComp<MobStateComponent>(other))
        {
            var id = MetaData(other).EntityPrototype?.ID ?? string.Empty;
            var human = id.Contains("Human", StringComparison.Ordinal);
            return human
                ? shield.EnabledModes.Contains("humanoids")
                : shield.EnabledModes.Contains("nonhumans");
        }

        return false;
    }

    private void RefreshShieldField(Entity<OxydShipShieldComponent> ent)
    {
        _fixtures.DestroyFixture(ent.Owner, "shield");
        if (!ent.Comp.IsRunning || ent.Comp.Integrity <= 0f || ent.Comp.FieldSize <= 0)
            return;

        var radius = Math.Clamp(ent.Comp.FieldSize, 1, 40);
        _fixtures.TryCreateFixture(
            ent.Owner,
            new PhysShapeCircle(radius),
            "shield",
            density: 1000f,
            hard: true,
            collisionLayer: (int) (CollisionGroup.BulletImpassable | CollisionGroup.MidImpassable | CollisionGroup.HighImpassable));
    }

    private void PushShieldState(Entity<OxydShipShieldComponent> ent)
    {
        if (!_ui.IsUiOpen(ent.Owner, OxydShieldUiKey.Key))
            return;

        var shield = ent.Comp;
        var hasReceiver = TryComp<ApcPowerReceiverComponent>(ent.Owner, out var rec);
        var upkeepWatts = ComputeUpkeepWatts(shield);
        _ui.SetUiState(ent.Owner, OxydShieldUiKey.Key, new OxydShieldState
        {
            HasConduit = hasReceiver,
            Running = shield.IsRunning,
            Integrity = shield.Integrity,
            Capacity = shield.Capacity,
            MitigationEm = shield.EnabledModes.Contains("photonic") ? 60f : 0f,
            MitigationPh = shield.EnabledModes.Contains("hyperkinetic") ? 60f : 0f,
            MitigationHe = shield.EnabledModes.Contains("atmos") ? 60f : 0f,
            MitigationMax = 60f,
            UpkeepKw = upkeepWatts / 1000f,
            TotalUseKw = hasReceiver && rec != null ? rec.PowerReceived / 1000f : 0f,
            FieldSize = shield.FieldSize,
            MaxFieldSize = shield.MaxFieldSize,
            InputCap = shield.InputCap,
            EnabledModes = new List<string>(shield.EnabledModes),
            EventLog = new List<string>(shield.EventLog),
            Hacked = HasComp<EmaggedComponent>(ent.Owner),
        });
    }

    [SubscribeLocalEvent]
    private void OnShieldMode(Entity<OxydShipShieldComponent> ent, ref OxydShieldModeMessage msg)
    {
        if (msg.On)
        {
            // Only known modes; hacked-only ones need a hacked (emagged) generator.
            var known = false;
            foreach (var def in OxydShieldModes.All)
            {
                if (def.Id != msg.ModeId)
                    continue;
                known = !def.HackedOnly || HasComp<EmaggedComponent>(ent);
                break;
            }
            if (!known)
                return;
            ent.Comp.EnabledModes.Add(msg.ModeId);
        }
        else
            ent.Comp.EnabledModes.Remove(msg.ModeId);
        Dirty(ent, ent.Comp);
        RefreshShieldField(ent);
        PushShieldState(ent);
    }

    [SubscribeLocalEvent]
    private void OnShieldFieldSize(Entity<OxydShipShieldComponent> ent, ref OxydShieldFieldSizeMessage msg)
    {
        ent.Comp.FieldSize = Math.Clamp(msg.Size, 0, ent.Comp.MaxFieldSize);
        Dirty(ent, ent.Comp);
        RefreshShieldField(ent);
        PushShieldState(ent);
    }

    [SubscribeLocalEvent]
    private void OnShieldInputCap(Entity<OxydShipShieldComponent> ent, ref OxydShieldInputCapMessage msg)
    {
        ent.Comp.InputCap = Math.Max(0f, msg.Kw);
        Dirty(ent, ent.Comp);
        PushShieldState(ent);
    }

    // --- Breaker box ---

    [SubscribeLocalEvent]
    private void OnBreakerUiOpened(Entity<OxydBreakerBoxComponent> ent, ref BoundUIOpenedEvent args)
    {
        EnsureComp<OxydActiveTechnomancerUiComponent>(ent.Owner);
        PushBreakerState(ent.Owner, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnBreakerUiClosed(Entity<OxydBreakerBoxComponent> ent, ref BoundUIClosedEvent args)
    {
        if (!_ui.IsUiOpen(ent.Owner, OxydBreakerUiKey.Key))
            RemComp<OxydActiveTechnomancerUiComponent>(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnBreakerToggle(Entity<OxydBreakerBoxComponent> ent, ref OxydBreakerToggleMessage msg)
    {
        ent.Comp.Enabled = msg.On;
        if (TryComp<ApcPowerReceiverComponent>(ent, out var rec))
            rec.PowerDisabled = !msg.On;
        Dirty(ent, ent.Comp);
        if (_ui.IsUiOpen(ent.Owner, OxydBreakerUiKey.Key))
            PushBreakerState(ent.Owner, ent.Comp);
    }

    private void PushBreakerState(EntityUid uid, OxydBreakerBoxComponent br)
    {
        var load = 0f;
        if (TryComp<ApcPowerReceiverComponent>(uid, out var rec))
            load = rec.Load;
        _ui.SetUiState(uid, OxydBreakerUiKey.Key, new OxydBreakerState { Enabled = br.Enabled, LoadWatts = load });
    }
}
