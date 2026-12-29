using Content.Server._Oxyd.Guns;
using Content.Shared._Oxyd.OxydGunSystem;
using Content.Shared._Oxyd.Supermatter;
using Content.Shared.DeviceLinking;
using Content.Shared.DeviceLinking.Events;
using Content.Shared.Power.Components;
using Content.Shared.Power.EntitySystems;
using Robust.Server.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Prototypes;

namespace Content.Server._Oxyd.Supermatter;

/// <summary>
/// Server simulation for <see cref="SupermatterEmitterComponent"/>:
/// activates/deactivates via <see cref="OperatingStateChanged"/> and fires frequency-tuned
/// beams through <see cref="ServerOxydGunSystem"/> using the emitter's configured
/// <see cref="OxydGunComponent"/> and <see cref="OxydGunLaserProviderComponent"/>.
/// </summary>
public sealed partial class SupermatterEmitterSystem : SharedSupermatterEmitterSystem
{
    // 1. EntitySystem dependencies
    [Dependency] private PointLightSystem _pointLight = default!;
    [Dependency] private ServerOxydGunSystem _oxydGun = default!;
    [Dependency] private SharedTransformSystem _transform = default!;

    // 2. EntityQuery dependencies
    [Dependency] private EntityQuery<OxydGunComponent> _gunQuery = default!;
    [Dependency] private EntityQuery<PowerStateComponent> _powerStateQuery = default!;

    // 3. Constant prototype IDs
    private static readonly ProtoId<SinkPortPrototype> OnPort = "On";
    private static readonly ProtoId<SinkPortPrototype> OffPort = "Off";
    private static readonly ProtoId<SinkPortPrototype> TogglePort = "Toggle";

    // 4. Constant values
    private const float MuzzleOffsetMeters = 0.5f;

    // 6. Overrides
    public override void Update(float frameTime)
    {
        base.Update(frameTime);

        var query = EntityQueryEnumerator<ActiveSupermatterEmitterComponent, SupermatterEmitterComponent, OxydGunComponent, TransformComponent>();
        while (query.MoveNext(out var uid, out _, out var comp, out var gun, out var xform))
        {
            if (TerminatingOrDeleted(uid) || !xform.Anchored || xform.MapID == MapId.Nullspace)
                continue;

            comp.FireAccumulator += frameTime;
            if (comp.FireAccumulator < comp.FireInterval)
                continue;

            comp.FireAccumulator -= comp.FireInterval;
            FireFrequencyBeam((uid, comp), (uid, gun), xform);
        }
    }

    protected override void OnFrequencyChanged(Entity<SupermatterEmitterComponent> ent)
    {
        base.OnFrequencyChanged(ent);
        SyncGunFiremodeToFrequency(ent);
        UpdateEmitterLight(ent);
    }

    // 7. Methods
    [SubscribeLocalEvent]
    private void OnStartup(Entity<SupermatterEmitterComponent> ent, ref ComponentStartup args)
    {
        SyncGunFiremodeToFrequency(ent);
        UpdateEmitterLight(ent);
        if (_powerStateQuery.TryComp(ent.Owner, out var powerState) && powerState.IsOperating)
            EnsureComp<ActiveSupermatterEmitterComponent>(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnOperatingStateChanged(Entity<SupermatterEmitterComponent> ent, ref OperatingStateChanged args)
    {
        if (args.IsOperating)
        {
            EnsureComp<ActiveSupermatterEmitterComponent>(ent.Owner);
        }
        else
        {
            ent.Comp.FireAccumulator = 0f;
            RemCompDeferred<ActiveSupermatterEmitterComponent>(ent.Owner);
        }

        UpdateEmitterLight(ent);
    }

    [SubscribeLocalEvent]
    private void OnAnchorChanged(Entity<SupermatterEmitterComponent> ent, ref AnchorStateChangedEvent args)
    {
        if (!args.Anchored && _powerStateQuery.TryComp(ent.Owner, out var powerState) && powerState.IsTurnedOn)
        {
            _powerState.SetWorkingState((ent.Owner, powerState), false);
        }
    }

    [SubscribeLocalEvent]
    private void OnSignalReceived(Entity<SupermatterEmitterComponent> ent, ref SignalReceivedEvent args)
    {
        if (!_powerStateQuery.TryComp(ent.Owner, out var powerState))
            return;

        if (args.Port == OnPort)
        {
            if (Transform(ent.Owner).Anchored)
                _powerState.SetWorkingState((ent.Owner, powerState), true);
        }
        else if (args.Port == OffPort)
        {
            _powerState.SetWorkingState((ent.Owner, powerState), false);
        }
        else if (args.Port == TogglePort)
        {
            var next = !powerState.IsTurnedOn;
            if (!next || Transform(ent.Owner).Anchored)
                _powerState.SetWorkingState((ent.Owner, powerState), next);
        }
    }

    private void SyncGunFiremodeToFrequency(Entity<SupermatterEmitterComponent> ent)
    {
        if (!_gunQuery.TryComp(ent.Owner, out var gun) || gun.InstanciatedFiremodes.Count == 0)
            return;

        var targetIndex = Math.Clamp((int) ent.Comp.Frequency, 0, gun.InstanciatedFiremodes.Count - 1);
        if (gun.selectedFiremodeIndex != targetIndex)
        {
            gun.selectedFiremodeIndex = targetIndex;
            Dirty(ent.Owner, gun);
        }
    }

    private void FireFrequencyBeam(
        Entity<SupermatterEmitterComponent> ent,
        Entity<OxydGunComponent> gun,
        TransformComponent xform)
    {
        if (gun.Comp.InstanciatedFiremodes.Count == 0)
            return;

        SyncGunFiremodeToFrequency(ent);

        var origin = _transform.GetMapCoordinates(ent.Owner, xform);
        var dir = _transform.GetWorldRotation(xform).ToWorldVec();
        var spawnPos = new MapCoordinates(origin.Position + dir * MuzzleOffsetMeters, origin.MapId);
        var targetPos = new MapCoordinates(spawnPos.Position + dir, origin.MapId);

        _oxydGun.TryFireGunAt(gun, ent.Owner, targetPos, spawnPos, shots: 1);
    }

    private void UpdateEmitterLight(Entity<SupermatterEmitterComponent> ent)
    {
        if (!_pointLight.TryGetLight(ent.Owner, out var light))
            return;

        var isOperating = _powerStateQuery.TryComp(ent.Owner, out var ps) && ps.IsOperating;
        _pointLight.SetColor(ent.Owner, GetFrequencyColor(ent.Comp.Frequency), light);
        _pointLight.SetEnabled(ent.Owner, isOperating, light);
    }
}
