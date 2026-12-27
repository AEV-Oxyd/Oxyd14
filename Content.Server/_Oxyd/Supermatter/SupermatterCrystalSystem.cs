using System.Numerics;
using Content.Server._Oxyd.Guns;
using Content.Server.Atmos.EntitySystems;
using Content.Server.Explosion.EntitySystems;
using Content.Shared._Oxyd.OxydGunSystem;
using Content.Shared._Oxyd.Supermatter;
using Content.Shared._Oxyd.ZLevels.Combat;
using Content.Shared._Oxyd.ZLevels.Systems;
using Content.Shared.Atmos;
using Content.Shared.DoAfter;
using Content.Shared.Examine;
using Content.Shared.Explosion;
using Content.Shared.Ghost.Components;
using Content.Shared.Gibbing;
using Content.Shared.Interaction;
using Content.Shared.Inventory;
using Content.Shared.Item;
using Content.Shared.Mobs.Components;
using Content.Shared.Popups;
using Robust.Server.GameObjects;
using Robust.Shared.Audio.Systems;
using Robust.Shared.Map;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Events;
using Robust.Shared.Prototypes;
using Robust.Shared.Random;

namespace Content.Server._Oxyd.Supermatter;

/// <summary>
/// Server-authoritative simulation for the Supermatter crystal:
/// frequency charging, gas release, universal-frequency laser emissions,
/// 5-stage cracking progression, seal paste stabilization, and contact annihilation.
/// </summary>
public sealed partial class SupermatterCrystalSystem : EntitySystem
{
    // 1. EntitySystem dependencies
    [Dependency] private AtmosphereSystem _atmos = default!;
    [Dependency] private ExplosionSystem _explosion = default!;
    [Dependency] private GibbingSystem _gibbing = default!;
    [Dependency] private InventorySystem _inventory = default!;
    [Dependency] private PointLightSystem _pointLight = default!;
    [Dependency] private ServerOxydProjectileSystem _projectiles = default!;
    [Dependency] private SharedAppearanceSystem _appearance = default!;
    [Dependency] private SharedAudioSystem _audio = default!;
    [Dependency] private SharedDoAfterSystem _doAfter = default!;
    [Dependency] private SharedPopupSystem _popup = default!;
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private SharedZLevelsSystem _zLevels = default!;
    [Dependency] private IRobustRandom _random = default!;

    // 2. EntityQuery dependencies
    private EntityQuery<SupermatterLaserFrequencyComponent> _laserFreqQuery;
    private EntityQuery<SupermatterProofComponent> _proofQuery;
    private EntityQuery<OxydProjectileComponent> _oxydProjQuery;
    private EntityQuery<GhostComponent> _ghostQuery;
    private EntityQuery<MobStateComponent> _mobStateQuery;
    private EntityQuery<ItemComponent> _itemQuery;
    private EntityQuery<PhysicsComponent> _physicsQuery;
    private EntityQuery<MetaDataComponent> _metaQuery;

    // 3. Constant prototype IDs
    private static readonly EntProtoId LaserLowPowerProto = "SupermatterLaserLowPower";
    private static readonly EntProtoId LaserStage1Proto = "SupermatterLaserStage1";
    private static readonly EntProtoId LaserStage3Proto = "SupermatterLaserStage3";
    private static readonly EntProtoId LaserStage5Proto = "SupermatterLaserStage5";
    private static readonly EntProtoId AshProto = "Ash";
    private static readonly ProtoId<ExplosionPrototype> SupermatterExplosionProto = "SupermatterOvercharged";

    // 4. Constant values
    private const float GasTickInterval = 1.0f;
    private const float LaserSpeed = 24f;
    private const float MaxLaserZSlope = 0.45f;
    private const float Stage1Duration = 300f; // 5 minutes
    private const float Stage2Duration = 300f; // 5 minutes
    private const float Stage3Duration = 180f; // 3 minutes
    private const float Stage4Duration = 180f; // 3 minutes
    private const float Stage5Duration = 120f; // 2 minutes
    private const float Stage5FlashInterval = 0.25f;
    private const float AshSpawnDistance = 1.0f;

    // 5. Variables and fields
    private static readonly Gas[] FrequencyGasMap =
    {
        Gas.Frezon,       // Purple
        Gas.Oxygen,       // Blue
        Gas.Nitrogen,     // Yellow
        Gas.Plasma,       // Orange
        Gas.Tritium,      // Red
        Gas.NitrousOxide, // Brown
    };

    private static readonly float[] StageDurations =
    {
        0f,
        Stage1Duration,
        Stage2Duration,
        Stage3Duration,
        Stage4Duration,
        Stage5Duration,
    };

    private readonly List<EntityUid> _toDeactivate = new();
    private readonly List<EntityUid> _toDetonate = new();

    // 6. Overrides
    public override void Initialize()
    {
        base.Initialize();

        _laserFreqQuery = GetEntityQuery<SupermatterLaserFrequencyComponent>();
        _proofQuery = GetEntityQuery<SupermatterProofComponent>();
        _oxydProjQuery = GetEntityQuery<OxydProjectileComponent>();
        _ghostQuery = GetEntityQuery<GhostComponent>();
        _mobStateQuery = GetEntityQuery<MobStateComponent>();
        _itemQuery = GetEntityQuery<ItemComponent>();
        _physicsQuery = GetEntityQuery<PhysicsComponent>();
        _metaQuery = GetEntityQuery<MetaDataComponent>();
    }

    public override void Update(float frameTime)
    {
        base.Update(frameTime);

        _toDeactivate.Clear();
        _toDetonate.Clear();

        var query = EntityQueryEnumerator<ActiveSupermatterCrystalComponent, SupermatterCrystalComponent, TransformComponent>();
        while (query.MoveNext(out var uid, out _, out var comp, out var xform))
        {
            if (TerminatingOrDeleted(uid) || xform.MapID == MapId.Nullspace)
                continue;

            var ent = (uid, comp);

            // 1. Passive charge decay across all 6 frequencies
            var anyCharge = false;
            var dirtyNeeded = false;
            for (var i = 0; i < comp.FrequencyCharges.Length; i++)
            {
                if (comp.FrequencyCharges[i] > 0f)
                {
                    comp.FrequencyCharges[i] = MathF.Max(0f, comp.FrequencyCharges[i] - comp.DecayPerSecond * frameTime);
                    if (comp.FrequencyCharges[i] > 0f)
                        anyCharge = true;
                    dirtyNeeded = true;
                }
            }

            // 2. Cracking stage initiation & progression
            if (comp.CrackStage == 0)
            {
                if (comp.AreAllFrequenciesAboveCrackThreshold())
                {
                    SetCrackStage(ent, 1, playSound: true);
                    dirtyNeeded = true;
                }
            }
            else
            {
                comp.CrackStageElapsed += frameTime;
                var stageLimit = GetStageDuration(comp.CrackStage);
                if (comp.CrackStageElapsed >= stageLimit)
                {
                    comp.CrackStageElapsed -= stageLimit;
                    if (comp.CrackStage < 5)
                    {
                        SetCrackStage(ent, comp.CrackStage + 1, playSound: true);
                        dirtyNeeded = true;
                    }
                    else
                    {
                        _toDetonate.Add(uid);
                        continue;
                    }
                }

                // Stage 5 flashing blue-violet point light
                if (comp.CrackStage == 5)
                {
                    comp.LightFlashAccumulator += frameTime;
                    if (comp.LightFlashAccumulator >= Stage5FlashInterval)
                    {
                        comp.LightFlashAccumulator -= Stage5FlashInterval;
                        comp.LightFlashToggle = !comp.LightFlashToggle;
                        UpdateCrystalLight(ent);
                    }
                }
            }

            // 3. Periodic gas release proportional to each frequency's charge
            comp.GasAccumulator += frameTime;
            if (comp.GasAccumulator >= GasTickInterval)
            {
                var gasDt = comp.GasAccumulator;
                comp.GasAccumulator = 0f;
                ReleaseGases(ent, xform, gasDt);
            }

            // 4. Universal-frequency laser emissions
            UpdateLaserEmissions(ent, xform, frameTime);

            if (dirtyNeeded)
                Dirty(uid, comp);

            if (!anyCharge && comp.CrackStage == 0)
                _toDeactivate.Add(uid);
        }

        for (var i = 0; i < _toDeactivate.Count; i++)
        {
            if (!TerminatingOrDeleted(_toDeactivate[i]))
                RemCompDeferred<ActiveSupermatterCrystalComponent>(_toDeactivate[i]);
        }

        for (var i = 0; i < _toDetonate.Count; i++)
        {
            var uid = _toDetonate[i];
            if (!TerminatingOrDeleted(uid) && TryComp<SupermatterCrystalComponent>(uid, out var comp))
                DetonateSupermatter((uid, comp));
        }
    }

    // 7. Methods
    [SubscribeLocalEvent]
    private void OnProjectileHit(Entity<SupermatterCrystalComponent> ent, ref OxydProjectileHitEvent args)
    {
        if (!_laserFreqQuery.TryComp(args.Projectile.Owner, out var laserFreq))
            return;

        ApplyFrequencyCharge(ent, laserFreq.Frequency, laserFreq.ChargeAmount);
    }

    [SubscribeLocalEvent]
    private void OnStartCollide(Entity<SupermatterCrystalComponent> ent, ref StartCollideEvent args)
    {
        var other = args.OtherEntity;
        if (TerminatingOrDeleted(other) || other == ent.Owner)
            return;

        if (_oxydProjQuery.HasComp(other) || _proofQuery.HasComp(other) || _ghostQuery.HasComp(other))
            return;

        if (IsAsh(other))
        {
            QueueDel(other);
            return;
        }

        if (_physicsQuery.TryComp(other, out var phys) && phys.BodyType == BodyType.Static)
            return;

        if (_mobStateQuery.HasComp(other))
        {
            if (!HasSupermatterGloves(other))
                AnnihilateEntity(ent, other);
            return;
        }

        if (_itemQuery.HasComp(other))
            AnnihilateEntity(ent, other);
    }

    [SubscribeLocalEvent]
    private void OnInteractHand(Entity<SupermatterCrystalComponent> ent, ref InteractHandEvent args)
    {
        if (args.Handled || _ghostQuery.HasComp(args.User))
            return;

        args.Handled = true;
        if (!HasSupermatterGloves(args.User))
        {
            AnnihilateEntity(ent, args.User);
            return;
        }

        _popup.PopupEntity(Loc.GetString("supermatter-touch-gloves-safe"), ent.Owner, args.User);
    }

    [SubscribeLocalEvent]
    private void OnInteractUsing(Entity<SupermatterCrystalComponent> ent, ref InteractUsingEvent args)
    {
        if (args.Handled || _ghostQuery.HasComp(args.User))
            return;

        if (!HasSupermatterGloves(args.User))
        {
            args.Handled = true;
            AnnihilateEntity(ent, args.User);
            return;
        }

        if (!TryComp<SupermatterSealPasteComponent>(args.Used, out var paste))
            return;

        args.Handled = true;

        if (ent.Comp.CrackStage <= 0)
        {
            _popup.PopupEntity(Loc.GetString("supermatter-seal-paste-not-cracking"), ent.Owner, args.User);
            return;
        }

        if (paste.UsesRemaining <= 0)
        {
            _popup.PopupEntity(Loc.GetString("supermatter-seal-paste-empty"), args.Used, args.User);
            return;
        }

        var doAfterArgs = new DoAfterArgs(
            EntityManager,
            args.User,
            TimeSpan.FromSeconds(paste.ApplyDelay),
            new SupermatterSealDoAfterEvent(),
            ent.Owner,
            target: ent.Owner,
            used: args.Used)
        {
            BreakOnMove = true,
            BreakOnDamage = true,
            NeedHand = true,
        };

        if (_doAfter.TryStartDoAfter(doAfterArgs))
            _popup.PopupEntity(Loc.GetString("supermatter-seal-paste-start"), ent.Owner, args.User);
    }

    [SubscribeLocalEvent]
    private void OnSealDoAfter(Entity<SupermatterCrystalComponent> ent, ref SupermatterSealDoAfterEvent args)
    {
        if (args.Cancelled || args.Handled || _ghostQuery.HasComp(args.User) || args.Used is not { } used)
            return;

        args.Handled = true;

        if (!HasSupermatterGloves(args.User))
        {
            AnnihilateEntity(ent, args.User);
            return;
        }

        if (!TryComp<SupermatterSealPasteComponent>(used, out var paste) || paste.UsesRemaining <= 0)
            return;

        paste.UsesRemaining--;
        Dirty(used, paste);

        _audio.PlayPvs(paste.ApplySound, ent.Owner);

        // Fight cracking progress and step down stages as needed
        var remainingHeal = paste.CrackSecondsHealed;
        while (remainingHeal > 0f && ent.Comp.CrackStage > 0)
        {
            if (ent.Comp.CrackStageElapsed > remainingHeal)
            {
                ent.Comp.CrackStageElapsed -= remainingHeal;
                remainingHeal = 0f;
            }
            else
            {
                remainingHeal -= ent.Comp.CrackStageElapsed;
                var prevStage = ent.Comp.CrackStage - 1;
                SetCrackStage(ent, prevStage, playSound: false);
                ent.Comp.CrackStageElapsed = prevStage > 0 ? GetStageDuration(prevStage) : 0f;
            }
        }

        // Trim frequency overcharge slightly so sealing gives engineers breathing room
        for (var i = 0; i < ent.Comp.FrequencyCharges.Length; i++)
        {
            ent.Comp.FrequencyCharges[i] = MathF.Max(0f, ent.Comp.FrequencyCharges[i] - paste.ChargeReduction);
        }

        Dirty(ent);

        if (ent.Comp.CrackStage == 0)
            _popup.PopupEntity(Loc.GetString("supermatter-seal-paste-stabilized"), ent.Owner, args.User);
        else
            _popup.PopupEntity(Loc.GetString("supermatter-seal-paste-applied", ("stage", ent.Comp.CrackStage)), ent.Owner, args.User);

        if (paste.UsesRemaining <= 0)
            QueueDel(used);
    }

    [SubscribeLocalEvent]
    private void OnExamined(Entity<SupermatterCrystalComponent> ent, ref ExaminedEvent args)
    {
        var overallPct = MathF.Round(ent.Comp.GetOverallRatio() * 100f);
        args.PushMarkup(Loc.GetString("supermatter-examine-overall", ("percent", overallPct)));

        if (ent.Comp.CrackStage > 0)
        {
            args.PushMarkup(Loc.GetString("supermatter-examine-cracking", ("stage", ent.Comp.CrackStage)));
        }

        if (!args.IsInDetailsRange)
            return;

        var max = MathF.Max(1f, ent.Comp.MaxChargePerFrequency);
        for (var i = 0; i < ent.Comp.FrequencyCharges.Length; i++)
        {
            var pct = MathF.Round(ent.Comp.FrequencyCharges[i] / max * 100f);
            var freqName = Loc.GetString($"supermatter-frequency-{((SupermatterFrequency) i).ToString().ToLowerInvariant()}");
            args.PushMarkup(Loc.GetString("supermatter-examine-frequency", ("frequency", freqName), ("percent", pct)));
        }
    }

    public void ApplyFrequencyCharge(Entity<SupermatterCrystalComponent> ent, SupermatterFrequency frequency, float amount)
    {
        if (amount <= 0f)
            return;

        var comp = ent.Comp;
        if (frequency == SupermatterFrequency.Universal)
        {
            for (var i = 0; i < comp.FrequencyCharges.Length; i++)
            {
                comp.FrequencyCharges[i] = MathF.Min(comp.HardCapPerFrequency, comp.FrequencyCharges[i] + amount);
            }
        }
        else
        {
            var idx = (int) frequency;
            if (idx >= 0 && idx < comp.FrequencyCharges.Length)
            {
                comp.FrequencyCharges[idx] = MathF.Min(comp.HardCapPerFrequency, comp.FrequencyCharges[idx] + amount);
            }
        }

        EnsureComp<ActiveSupermatterCrystalComponent>(ent.Owner);
        Dirty(ent);
    }

    private void ReleaseGases(Entity<SupermatterCrystalComponent> ent, TransformComponent xform, float dt)
    {
        if (xform.GridUid is not { } gridUid)
            return;

        var indices = _transform.GetGridTilePositionOrDefault((ent.Owner, xform));
        var tileMix = _atmos.GetTileMixture(gridUid, xform.MapUid, indices, excite: true);
        if (tileMix == null)
            return;

        var comp = ent.Comp;
        var stageGasMultiplier = comp.CrackStage switch
        {
            <= 1 => 1.0f,
            2 => 2.2f,
            3 => 2.8f,
            4 => 3.5f,
            _ => 4.5f,
        };

        var max = MathF.Max(1f, comp.MaxChargePerFrequency);
        var addedMixture = new GasMixture(Atmospherics.CellVolume)
        {
            Temperature = comp.GasReleaseTemperature + comp.CrackStage * 45f,
        };

        var anyAdded = false;
        for (var i = 0; i < comp.FrequencyCharges.Length && i < FrequencyGasMap.Length; i++)
        {
            var charge = comp.FrequencyCharges[i];
            if (charge <= 0.1f)
                continue;

            var ratio = charge / max;
            var moles = comp.BaseGasMolesPerSecond * ratio * stageGasMultiplier * dt;
            if (moles <= 0f)
                continue;

            addedMixture.AdjustMoles(FrequencyGasMap[i], moles);
            anyAdded = true;
        }

        if (anyAdded)
            _atmos.Merge(tileMix, addedMixture);
    }

    private void UpdateLaserEmissions(Entity<SupermatterCrystalComponent> ent, TransformComponent xform, float frameTime)
    {
        var comp = ent.Comp;
        var overallRatio = comp.GetOverallRatio();

        // Normal state: no emissions below 30% overall charge.
        // Cracking stages 1..5: ALWAYS fire universal-frequency lasers.
        if (comp.CrackStage == 0 && overallRatio < comp.MinEmissionOverallRatio)
            return;

        var activeFreqs = comp.CountActiveFrequencies();
        var interval = comp.CrackStage switch
        {
            0 => MathF.Max(0.65f, 3.2f - activeFreqs * 0.4f),
            1 => 1.6f,
            2 => 1.3f,
            3 => 1.0f,
            4 => 0.8f,
            _ => 0.55f,
        };

        comp.LaserAccumulator += frameTime;
        if (comp.LaserAccumulator < interval)
            return;

        comp.LaserAccumulator -= interval;

        var laserProto = comp.CrackStage switch
        {
            0 => LaserLowPowerProto,
            1 or 2 => LaserStage1Proto,
            3 or 4 => LaserStage3Proto,
            _ => LaserStage5Proto,
        };

        var beamCount = comp.CrackStage switch
        {
            0 => Math.Max(1, (activeFreqs + 1) / 2),
            1 or 2 => 2,
            3 or 4 => 3,
            _ => 4,
        };

        var origin = _transform.GetMapCoordinates(ent.Owner, xform);
        var originZ = _zLevels.GetDepth(origin.MapId) + SharedZBallisticSystem.DefaultShipMountLocalZ;
        for (var i = 0; i < beamCount; i++)
        {
            var angle = _random.NextAngle();
            var dir = angle.ToVec();
            var zSlope = _random.NextFloat(-MaxLaserZSlope, MaxLaserZSlope);
            var spawnPos = new MapCoordinates(origin.Position + dir * 0.6f, origin.MapId);
            _projectiles.SpawnServerProjectile(
                laserProto,
                spawnPos,
                dir,
                LaserSpeed,
                ent.Owner,
                ent.Owner,
                originZ: originZ,
                zDeltaPerMeter: zSlope,
                hasZTrajectory: true);
        }

        _audio.PlayPvs(comp.LaserFireSound, ent.Owner);
    }

    private void SetCrackStage(Entity<SupermatterCrystalComponent> ent, int newStage, bool playSound)
    {
        newStage = Math.Clamp(newStage, 0, 5);
        if (ent.Comp.CrackStage == newStage)
            return;

        ent.Comp.CrackStage = newStage;
        ent.Comp.CrackStageElapsed = 0f;
        ent.Comp.LightFlashAccumulator = 0f;

        _appearance.SetData(ent.Owner, SupermatterVisuals.CrackStage, newStage);
        UpdateCrystalLight(ent);

        if (playSound && newStage > 0)
            _audio.PlayPvs(ent.Comp.CrackStageSound, ent.Owner);

        Dirty(ent);
    }

    private void UpdateCrystalLight(Entity<SupermatterCrystalComponent> ent)
    {
        if (!_pointLight.TryGetLight(ent.Owner, out var light))
            return;

        var (color, energy, radius) = ent.Comp.CrackStage switch
        {
            0 => (Color.FromHex("#FFEE44"), 3.0f, 4.5f),
            1 => (Color.FromHex("#FFE033"), 3.8f, 5.5f),
            2 => (Color.FromHex("#FFD033"), 4.5f, 6.5f),
            3 => (Color.FromHex("#88F0D8"), 5.5f, 7.5f),
            4 => (Color.FromHex("#3399FF"), 7.0f, 9.0f),
            _ => ent.Comp.LightFlashToggle
                ? (Color.FromHex("#5577FF"), 9.5f, 11.5f)
                : (Color.FromHex("#AA44FF"), 9.5f, 11.5f),
        };

        _pointLight.SetColor(ent.Owner, color, light);
        _pointLight.SetEnergy(ent.Owner, energy, light);
        _pointLight.SetRadius(ent.Owner, radius, light);
    }

    private void DetonateSupermatter(Entity<SupermatterCrystalComponent> ent)
    {
        _audio.PlayPvs(ent.Comp.AnnihilateSound, ent.Owner);
        _explosion.QueueExplosion(
            ent.Owner,
            SupermatterExplosionProto,
            totalIntensity: 4000f,
            slope: 3f,
            maxTileIntensity: 35f,
            canCreateVacuum: true);
        QueueDel(ent.Owner);
    }

    private bool HasSupermatterGloves(EntityUid user)
    {
        if (_proofQuery.HasComp(user))
            return true;

        return _inventory.TryGetSlotEntity(user, "gloves", out var gloves) && _proofQuery.HasComp(gloves);
    }

    private bool IsAsh(EntityUid uid)
    {
        return _metaQuery.TryComp(uid, out var meta) && meta.EntityPrototype?.ID == AshProto.Id;
    }

    private void AnnihilateEntity(Entity<SupermatterCrystalComponent> crystal, EntityUid target)
    {
        if (TerminatingOrDeleted(target) || _ghostQuery.HasComp(target) || _proofQuery.HasComp(target) || IsAsh(target))
            return;

        var crystalPos = _transform.GetMapCoordinates(crystal.Owner);
        var targetPos = _transform.GetMapCoordinates(target);
        var offset = targetPos.Position - crystalPos.Position;
        var dist = offset.Length();
        var dir = dist > 0.001f ? offset / dist : _random.NextAngle().ToVec();
        var ashCoords = new MapCoordinates(crystalPos.Position + dir * MathF.Max(dist, AshSpawnDistance), crystalPos.MapId);

        _audio.PlayPvs(crystal.Comp.AnnihilateSound, crystal.Owner);
        _popup.PopupEntity(Loc.GetString("supermatter-annihilated", ("target", target)), crystal.Owner, PopupType.LargeCaution);

        if (_mobStateQuery.HasComp(target))
        {
            _gibbing.Gib(target, dropGiblets: false);
        }
        else
        {
            QueueDel(target);
        }

        Spawn(AshProto, ashCoords);
    }

    private static float GetStageDuration(int stage)
    {
        if (stage < 1 || stage >= StageDurations.Length)
            return Stage1Duration;

        return StageDurations[stage];
    }
}
