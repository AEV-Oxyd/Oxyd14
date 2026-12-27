using Content.Server._Oxyd.Guns;
using Content.Shared._Oxyd.Supermatter;
using Content.Shared.DeviceLinking;
using Content.Shared.DeviceLinking.Events;
using Content.Shared.Power.Components;
using Content.Shared.Power.EntitySystems;
using Robust.Server.GameObjects;
using Robust.Shared.Audio.Systems;
using Robust.Shared.Map;
using Robust.Shared.Prototypes;

namespace Content.Server._Oxyd.Supermatter;

/// <summary>
/// Server simulation for <see cref="SupermatterEmitterComponent"/>:
/// activates/deactivates via <see cref="OperatingStateChanged"/> and fires frequency-tuned
/// <see cref="Content.Shared._Oxyd.OxydGunSystem.OxydProjectileComponent"/> beams.
/// </summary>
public sealed partial class SupermatterEmitterSystem : SharedSupermatterEmitterSystem
{
    // 1. EntitySystem dependencies
    [Dependency] private PointLightSystem _pointLight = default!;
    [Dependency] private ServerOxydProjectileSystem _projectiles = default!;
    [Dependency] private SharedAudioSystem _audio = default!;
    [Dependency] private SharedTransformSystem _transform = default!;

    // 3. Constant prototype IDs
    private static readonly EntProtoId BeamPurpleProto = "SupermatterEmitterBeamPurple";
    private static readonly EntProtoId BeamBlueProto = "SupermatterEmitterBeamBlue";
    private static readonly EntProtoId BeamYellowProto = "SupermatterEmitterBeamYellow";
    private static readonly EntProtoId BeamOrangeProto = "SupermatterEmitterBeamOrange";
    private static readonly EntProtoId BeamRedProto = "SupermatterEmitterBeamRed";
    private static readonly EntProtoId BeamBrownProto = "SupermatterEmitterBeamBrown";

    private static readonly ProtoId<SinkPortPrototype> OnPort = "On";
    private static readonly ProtoId<SinkPortPrototype> OffPort = "Off";
    private static readonly ProtoId<SinkPortPrototype> TogglePort = "Toggle";

    // 6. Overrides
    public override void Update(float frameTime)
    {
        base.Update(frameTime);

        var query = EntityQueryEnumerator<ActiveSupermatterEmitterComponent, SupermatterEmitterComponent, TransformComponent>();
        while (query.MoveNext(out var uid, out _, out var comp, out var xform))
        {
            if (TerminatingOrDeleted(uid) || !xform.Anchored || xform.MapID == MapId.Nullspace)
                continue;

            comp.FireAccumulator += frameTime;
            if (comp.FireAccumulator < comp.FireInterval)
                continue;

            comp.FireAccumulator -= comp.FireInterval;
            FireFrequencyBeam((uid, comp), xform);
        }
    }

    protected override void OnFrequencyChanged(Entity<SupermatterEmitterComponent> ent)
    {
        base.OnFrequencyChanged(ent);
        UpdateEmitterLight(ent);
    }

    // 7. Methods
    [SubscribeLocalEvent]
    private void OnStartup(Entity<SupermatterEmitterComponent> ent, ref ComponentStartup args)
    {
        UpdateEmitterLight(ent);
        if (TryComp<PowerStateComponent>(ent.Owner, out var powerState) && powerState.IsOperating)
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
        if (!args.Anchored && TryComp<PowerStateComponent>(ent.Owner, out var powerState) && powerState.IsTurnedOn)
        {
            _powerState.SetWorkingState((ent.Owner, powerState), false);
        }
    }

    [SubscribeLocalEvent]
    private void OnSignalReceived(Entity<SupermatterEmitterComponent> ent, ref SignalReceivedEvent args)
    {
        if (!TryComp<PowerStateComponent>(ent.Owner, out var powerState))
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

    private void FireFrequencyBeam(Entity<SupermatterEmitterComponent> ent, TransformComponent xform)
    {
        var origin = _transform.GetMapCoordinates(ent.Owner, xform);
        var dir = _transform.GetWorldRotation(xform).ToWorldVec();
        var spawnPos = new MapCoordinates(origin.Position + dir * 0.5f, origin.MapId);
        var beamProto = GetBeamPrototype(ent.Comp.Frequency);

        _projectiles.SpawnServerProjectile(
            beamProto,
            spawnPos,
            dir,
            ent.Comp.ProjectileSpeed,
            ent.Owner,
            ent.Owner);

        _audio.PlayPvs(ent.Comp.FireSound, ent.Owner);
    }

    private void UpdateEmitterLight(Entity<SupermatterEmitterComponent> ent)
    {
        if (!_pointLight.TryGetLight(ent.Owner, out var light))
            return;

        var isOperating = TryComp<PowerStateComponent>(ent.Owner, out var ps) && ps.IsOperating;
        _pointLight.SetColor(ent.Owner, GetFrequencyColor(ent.Comp.Frequency), light);
        _pointLight.SetEnabled(ent.Owner, isOperating, light);
    }

    private static EntProtoId GetBeamPrototype(SupermatterFrequency frequency)
    {
        return frequency switch
        {
            SupermatterFrequency.Purple => BeamPurpleProto,
            SupermatterFrequency.Blue => BeamBlueProto,
            SupermatterFrequency.Yellow => BeamYellowProto,
            SupermatterFrequency.Orange => BeamOrangeProto,
            SupermatterFrequency.Red => BeamRedProto,
            SupermatterFrequency.Brown => BeamBrownProto,
            _ => BeamYellowProto,
        };
    }
}
