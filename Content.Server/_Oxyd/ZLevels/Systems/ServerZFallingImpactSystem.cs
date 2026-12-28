using Content.Server.Atmos.Components;
using Content.Shared._Oxyd.Armour;
using Content.Shared._Oxyd.Damage;
using Content.Shared._Oxyd.Limbs;
using Content.Shared._Oxyd.OxydGunSystem;
using Content.Shared._Oxyd.ZLevels.Components;
using Content.Shared._Oxyd.ZLevels.Events;
using Content.Shared._Oxyd.ZLevels.Systems;
using Content.Shared.Armor;
using Content.Shared.Chemistry.Components.SolutionManager;
using Content.Shared.Chemistry.EntitySystems;
using Content.Shared.Damage;
using Content.Shared.Damage.Components;
using Content.Shared.Damage.Prototypes;
using Content.Shared.Damage.Systems;
using Content.Shared.Inventory;
using Content.Shared.Item;
using Content.Shared.Mobs.Components;
using Content.Shared.Popups;
using Content.Shared.Projectiles;
using Content.Shared.Stunnable;
using Content.Shared.Tag;
using Content.Shared.Weapons.Ranged.Components;
using Robust.Shared.Audio;
using Robust.Shared.Audio.Systems;
using Robust.Shared.Containers;
using Robust.Shared.Physics.Components;
using Robust.Shared.Prototypes;
using Robust.Shared.Random;

namespace Content.Server._Oxyd.ZLevels.Systems;

/// <summary>
/// Computed head-crush damage and stun parameters for an object falling onto a mob from above.
/// </summary>
public readonly record struct FallingObjectImpactProfile(
    float EffectiveMassKg,
    float HeadBluntDamage,
    float ArmorPen,
    float StunChance,
    float StunSeconds,
    bool IsHeavyLethal);

/// <summary>
/// Generalized heavy-item / structure falling crush &amp; head-stun system across Z-levels:
/// <list type="bullet">
/// <item>Bullets, cartridges, grenades, and tiny/lightweight items cause zero stun and zero crush.</item>
/// <item>Medium items (e.g. wrenches ~5 kg, toolboxes, chairs) deal head blunt damage and can stun an
/// unhelmeted victim with probability scaling with the number of Z-levels fallen; a protective helmet
/// prevents wrench-class stun and mitigates damage.</item>
/// <item>Heavy structures &amp; tanks (e.g. water/welding fuel tanks ~100+ kg, crates ~49 kg) inflict severe
/// to lethal head crush damage and guaranteed knockdown/paralyze scaling with Z-levels fallen.</item>
/// </list>
/// </summary>
public sealed partial class ServerZFallingImpactSystem : EntitySystem
{
    [Dependency] private IPrototypeManager _proto = default!;
    [Dependency] private IRobustRandom _random = default!;
    [Dependency] private EntityLookupSystem _lookup = default!;
    [Dependency] private SharedAudioSystem _audio = default!;
    [Dependency] private SharedContainerSystem _containers = default!;
    [Dependency] private SharedPopupSystem _popup = default!;
    [Dependency] private SharedSolutionContainerSystem _solutions = default!;
    [Dependency] private SharedStunSystem _stun = default!;
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private DamageableSystem _damageable = default!;
    [Dependency] private InventorySystem _inventory = default!;
    [Dependency] private OxydDamageSystem _oxydDamage = default!;
    [Dependency] private TagSystem _tags = default!;

    private EntityQuery<PhysicsComponent> _physQuery;
    private EntityQuery<ZPhysicsComponent> _zPhysQuery;
    private EntityQuery<ItemComponent> _itemQuery;
    private EntityQuery<SolutionManagerComponent> _solutionManagerQuery;
    private EntityQuery<ContainerManagerComponent> _containerManagerQuery;
    private EntityQuery<MobStateComponent> _mobStateQuery;
    private EntityQuery<OxydDamageableComponent> _oxydDamageableQuery;
    private EntityQuery<DamageableComponent> _damageableQuery;
    private EntityQuery<OxydArmourComponent> _oxydArmourQuery;
    private EntityQuery<ArmorComponent> _armorQuery;
    private EntityQuery<PressureProtectionComponent> _pressureProtQuery;
    private EntityQuery<ProjectileComponent> _vanillaProjQuery;
    private EntityQuery<OxydProjectileComponent> _oxydProjQuery;
    private EntityQuery<CartridgeAmmoComponent> _cartridgeQuery;
    private EntityQuery<MetaDataComponent> _metaQuery;

    private static readonly ProtoId<DamageTypePrototype> BluntDamageType = "Blunt";
    private static readonly ProtoId<ItemSizePrototype> TinyItemSize = "Tiny";
    private static readonly ProtoId<TagPrototype> GrenadeTag = "Grenade";
    private static readonly ProtoId<TagPrototype> HandGrenadeTag = "HandGrenade";
    private static readonly ProtoId<TagPrototype> CartridgeTag = "Cartridge";

    /// <summary>Minimum effective mass (kg) required to deal falling-object impact damage/stun.</summary>
    public const float MinCrushMassKg = 3.5f;

    /// <summary>Mass threshold (kg) at which falling objects enter the heavy/lethal crush tier.</summary>
    public const float HeavyCrushMassKg = 25.0f;

    /// <summary>Medium-tier mass below which a protective helmet fully blocks stun.</summary>
    public const float HelmetFullStunBlockMaxMassKg = 15.0f;

    /// <summary>Mass threshold above which even a helmet cannot prevent heavy paralyze.</summary>
    public const float HeavyAlwaysStunMassKg = 60.0f;

    private const float ImpactLookupRadius = 0.50f;
    private const float VictimMaxLocalZ = 0.45f;
    private const float ReagentMassPerUnitKg = 0.04f;
    private const float MaxContainedBonusMassKg = 200.0f;

    private readonly SoundSpecifier _mediumHitSound = new SoundPathSpecifier("/Audio/Weapons/smash.ogg");
    private readonly SoundSpecifier _heavyCrushSound = new SoundPathSpecifier("/Audio/Effects/clang.ogg");
    private readonly SoundSpecifier _mobFallLandSound = new SoundPathSpecifier("/Audio/Effects/bodyfall1.ogg");
    private readonly HashSet<Entity<MobStateComponent>> _victimScratch = new();

    public override void Initialize()
    {
        base.Initialize();

        _physQuery = GetEntityQuery<PhysicsComponent>();
        _zPhysQuery = GetEntityQuery<ZPhysicsComponent>();
        _itemQuery = GetEntityQuery<ItemComponent>();
        _solutionManagerQuery = GetEntityQuery<SolutionManagerComponent>();
        _containerManagerQuery = GetEntityQuery<ContainerManagerComponent>();
        _mobStateQuery = GetEntityQuery<MobStateComponent>();
        _oxydDamageableQuery = GetEntityQuery<OxydDamageableComponent>();
        _damageableQuery = GetEntityQuery<DamageableComponent>();
        _oxydArmourQuery = GetEntityQuery<OxydArmourComponent>();
        _armorQuery = GetEntityQuery<ArmorComponent>();
        _pressureProtQuery = GetEntityQuery<PressureProtectionComponent>();
        _vanillaProjQuery = GetEntityQuery<ProjectileComponent>();
        _oxydProjQuery = GetEntityQuery<OxydProjectileComponent>();
        _cartridgeQuery = GetEntityQuery<CartridgeAmmoComponent>();
        _metaQuery = GetEntityQuery<MetaDataComponent>();
    }

    [SubscribeLocalEvent]
    private void OnFallImpact(Entity<TransformComponent> ent, ref ZLevelFallImpactEvent args)
    {
        if (args.DecksFallen <= 0 || TerminatingOrDeleted(ent.Owner))
            return;

        if (_containers.IsEntityInContainer(ent.Owner))
            return;

        // Mobs falling take scaling blunt damage distributed across their entire body.
        if (_mobStateQuery.HasComp(ent.Owner))
        {
            ApplyMobSelfFallDamage(ent.Owner, args.DecksFallen, args.ImpactSpeed);
            return;
        }

        var effectiveMass = ComputeEffectiveFallingMassKg(ent.Owner);
        if (effectiveMass < MinCrushMassKg)
            return;

        var impactMapCoords = _transform.GetMapCoordinates(ent.Owner);
        _victimScratch.Clear();
        _lookup.GetEntitiesInRange(impactMapCoords, ImpactLookupRadius, _victimScratch);

        if (_victimScratch.Count == 0)
            return;

        var objectName = Name(ent.Owner);

        foreach (var victim in _victimScratch)
        {
            var victimUid = victim.Owner;
            if (victimUid == ent.Owner || TerminatingOrDeleted(victimUid))
                continue;

            if (_containers.IsEntityInContainer(victimUid))
                continue;

            if (_zPhysQuery.TryComp(victimUid, out var victimZ) && victimZ.LocalPosition > VictimMaxLocalZ)
                continue;

            var hasHelmet = HasProtectiveHelmet(victimUid, out var hasOxydHeadArmour);
            var profile = ComputeImpactProfile(effectiveMass, args.DecksFallen, hasHelmet);

            if (profile.HeadBluntDamage <= 0f && profile.StunChance <= 0f)
                continue;

            ApplyImpactToVictim(ent.Owner, objectName, victimUid, profile, hasHelmet, hasOxydHeadArmour);
        }

        _victimScratch.Clear();
    }

    /// <summary>
    /// Computes the effective falling mass (kg) of <paramref name="uid"/> including its physics fixture mass,
    /// contained liquid reagent mass (e.g. water/fuel tanks), and shallow contained entity mass (e.g. loaded crates).
    /// Returns <c>0</c> for exempt projectiles, cartridges, grenades, and tiny light items.
    /// </summary>
    public float ComputeEffectiveFallingMassKg(EntityUid uid)
    {
        if (TerminatingOrDeleted(uid))
            return 0f;

        if (_vanillaProjQuery.HasComp(uid) ||
            _oxydProjQuery.HasComp(uid) ||
            _cartridgeQuery.HasComp(uid))
        {
            return 0f;
        }

        if (_tags.HasAnyTag(uid, GrenadeTag, HandGrenadeTag, CartridgeTag))
            return 0f;

        var baseMass = 0f;
        if (_physQuery.TryComp(uid, out var phys))
            baseMass = MathF.Max(phys.Mass, phys.FixturesMass);

        var reagentMass = 0f;
        if (_solutionManagerQuery.TryComp(uid, out var solMan))
        {
            foreach (var (_, solEnt) in _solutions.EnumerateSolutions((uid, solMan)))
            {
                reagentMass += solEnt.Comp.Solution.Volume.Float() * ReagentMassPerUnitKg;
            }
        }

        var containedMass = 0f;
        if (_containerManagerQuery.TryComp(uid, out var containerMan))
        {
            foreach (var container in containerMan.Containers.Values)
            {
                foreach (var item in container.ContainedEntities)
                {
                    if (_physQuery.TryComp(item, out var itemPhys))
                        containedMass += MathF.Max(itemPhys.Mass, itemPhys.FixturesMass);
                }
            }

            if (containedMass > MaxContainedBonusMassKg)
                containedMass = MaxContainedBonusMassKg;
        }

        var totalMass = baseMass + reagentMass + containedMass;

        // Tiny items (screws, pills, casings, pens) never stun unless genuinely heavy.
        if (_itemQuery.TryComp(uid, out var itemComp) &&
            itemComp.Size == TinyItemSize &&
            totalMass < MinCrushMassKg + 0.5f)
        {
            return 0f;
        }

        return totalMass;
    }

    /// <summary>
    /// Determines whether <paramref name="victim"/> is wearing a protective helmet in their <c>head</c> slot.
    /// Cloth hats, caps, and hoods return <c>false</c>.
    /// </summary>
    public bool HasProtectiveHelmet(EntityUid victim, out bool hasOxydHeadArmour)
    {
        hasOxydHeadArmour = false;

        if (!_inventory.TryGetSlotEntity(victim, "head", out var headUid) ||
            TerminatingOrDeleted(headUid.Value))
        {
            return false;
        }

        var head = headUid.Value;

        if (_oxydArmourQuery.TryComp(head, out var oxydArmour))
        {
            if ((oxydArmour.Runtime.CoveredLimbs & OxydLimb.Head) != OxydLimb.None)
            {
                hasOxydHeadArmour = true;
                return true;
            }

            for (var i = 0; i < oxydArmour.Layers.Count; i++)
            {
                if ((oxydArmour.Layers[i].CoveredLimbs & OxydLimb.Head) != OxydLimb.None &&
                    oxydArmour.Layers[i].FlatBlocks.Count > 0)
                {
                    hasOxydHeadArmour = true;
                    return true;
                }
            }
        }

        if (_armorQuery.HasComp(head) && TryComp<InventoryComponent>(victim, out var invComp))
        {
            var coeffQuery = new CoefficientQueryEvent(SlotFlags.HEAD);
            _inventory.RelayEvent((victim, invComp), coeffQuery);
            if (coeffQuery.DamageModifiers.Coefficients.TryGetValue(BluntDamageType, out var coeff) && coeff < 0.99f)
                return true;

            if (coeffQuery.DamageModifiers.FlatReductions.TryGetValue(BluntDamageType, out var flat) && flat > 0f)
                return true;
        }

        if (_pressureProtQuery.HasComp(head))
            return true;

        if (_metaQuery.TryComp(head, out var meta) && meta.EntityPrototype is { } proto)
        {
            var id = proto.ID;
            if (id.Contains("Helmet", StringComparison.OrdinalIgnoreCase) ||
                id.Contains("Hardhat", StringComparison.OrdinalIgnoreCase) ||
                id.Contains("Hardsuit", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Computes the deterministic head-impact damage and stun profile for an object of
    /// <paramref name="effectiveMassKg"/> falling <paramref name="decksFallen"/> Z-levels.
    /// </summary>
    public static FallingObjectImpactProfile ComputeImpactProfile(
        float effectiveMassKg,
        int decksFallen,
        bool hasHelmet)
    {
        if (decksFallen <= 0 || effectiveMassKg < MinCrushMassKg)
            return new FallingObjectImpactProfile(effectiveMassKg, 0f, 0f, 0f, 0f, false);

        var extraDecks = Math.Max(0, decksFallen - 1);

        if (effectiveMassKg >= HeavyCrushMassKg)
        {
            var massFactor = MathF.Sqrt(effectiveMassKg / HeavyCrushMassKg);
            var deckScale = 1f + 0.65f * extraDecks;
            var damage = 55f * massFactor * deckScale;
            var armorPen = Math.Clamp(10f * massFactor + 8f * extraDecks, 10f, 60f);

            var stunChance = (!hasHelmet || effectiveMassKg >= HeavyAlwaysStunMassKg || decksFallen >= 2)
                ? 1.0f
                : 0.75f;
            var stunSeconds = Math.Clamp(2.5f + 1.25f * extraDecks + 0.5f * massFactor, 2.5f, 8.0f);

            return new FallingObjectImpactProfile(effectiveMassKg, damage, armorPen, stunChance, stunSeconds, true);
        }

        // Medium tier [3.5 kg .. 25 kg): wrenches (~5 kg), toolboxes, gas tanks, chairs, tables.
        var t = Math.Clamp((effectiveMassKg - MinCrushMassKg) / (HeavyCrushMassKg - MinCrushMassKg), 0f, 1f);
        var medDeckScale = 1f + 0.55f * extraDecks;
        var medDamage = (6f + 24f * t) * medDeckScale;
        var baseStunChance = Math.Clamp(0.25f + 0.30f * t + 0.25f * extraDecks, 0.15f, 1.0f);
        var medStunSeconds = Math.Clamp(1.5f + 0.75f * extraDecks + 0.75f * t, 1.25f, 4.5f);

        if (hasHelmet)
        {
            if (effectiveMassKg < HelmetFullStunBlockMaxMassKg)
                baseStunChance = 0f;
            else
                baseStunChance *= 0.30f;
        }

        return new FallingObjectImpactProfile(effectiveMassKg, medDamage, 0f, baseStunChance, medStunSeconds, false);
    }

    private void ApplyImpactToVictim(
        EntityUid fallingEnt,
        string objectName,
        EntityUid victimUid,
        FallingObjectImpactProfile profile,
        bool hasHelmet,
        bool hasOxydHeadArmour)
    {
        var appliedDamage = profile.HeadBluntDamage;

        if (appliedDamage > 0f)
        {
            if (_oxydDamageableQuery.HasComp(victimUid))
            {
                // If the victim has a helmet without OxydArmour (e.g. vanilla helmet prototype),
                // still apply helmet blunt mitigation cleanly.
                var oxydDmgAmount = (hasHelmet && !hasOxydHeadArmour)
                    ? appliedDamage * (profile.IsHeavyLethal ? 0.75f : 0.40f)
                    : appliedDamage;

                Span<OxydDamage> damages =
                [
                    new OxydDamage(
                        OxydDamageType.Blunt,
                        [new OxydDamageEntry(oxydDmgAmount, profile.ArmorPen)]),
                ];

                _oxydDamage.TryApplyDamage(
                    victimUid,
                    damages,
                    OxydLimb.Head,
                    origin: fallingEnt,
                    source: fallingEnt);
            }
            else if (_damageableQuery.HasComp(victimUid) &&
                     _proto.TryIndex(BluntDamageType, out var bluntProto))
            {
                var vanillaDmgAmount = hasHelmet
                    ? appliedDamage * (profile.IsHeavyLethal ? 0.75f : 0.40f)
                    : appliedDamage;
                var spec = new DamageSpecifier(bluntProto, vanillaDmgAmount);
                _damageable.TryChangeDamage(victimUid, spec, origin: fallingEnt);
            }
        }

        var stunned = profile.StunChance > 0f && _random.Prob(profile.StunChance);
        if (stunned)
        {
            _stun.TryUpdateParalyzeDuration(victimUid, TimeSpan.FromSeconds(profile.StunSeconds), visualized: true);
        }

        var sound = profile.IsHeavyLethal ? _heavyCrushSound : _mediumHitSound;
        _audio.PlayPvs(sound, victimUid, AudioParams.Default.WithVariation(0.12f));

        if (profile.IsHeavyLethal)
        {
            _popup.PopupEntity(
                $"The falling {objectName} crushes {Name(victimUid)} from above!",
                victimUid,
                PopupType.LargeCaution);
        }
        else if (stunned)
        {
            _popup.PopupEntity(
                $"The falling {objectName} slams into {Name(victimUid)}'s head, knocking them out!",
                victimUid,
                PopupType.MediumCaution);
        }
        else if (hasHelmet)
        {
            _popup.PopupEntity(
                $"The falling {objectName} clangs off {Name(victimUid)}'s helmet!",
                victimUid,
                PopupType.SmallCaution);
        }
        else
        {
            _popup.PopupEntity(
                $"The falling {objectName} strikes {Name(victimUid)} from above!",
                victimUid,
                PopupType.SmallCaution);
        }
    }

    /// <summary>
    /// Computes total whole-body blunt damage for a mob falling <paramref name="decksFallen"/> Z-levels.
    /// Scales quadratically with decks fallen (18 / 54 / 108 / 180 for 1 / 2 / 3 / 4 decks).
    /// </summary>
    public static float ComputeMobFallDamage(int decksFallen, float impactSpeed)
    {
        if (decksFallen <= 0)
            return 0f;

        var baseDamage = 18f * decksFallen + 9f * decksFallen * (decksFallen - 1);
        var speedBonus = MathF.Max(0f, impactSpeed - SharedZPhysicsSystem.FallImpactSpeedThreshold) * 1.5f;
        return baseDamage + speedBonus;
    }

    private void ApplyMobSelfFallDamage(EntityUid mobUid, int decksFallen, float impactSpeed)
    {
        var totalDamage = ComputeMobFallDamage(decksFallen, impactSpeed);
        if (totalDamage <= 0f)
            return;

        if (_oxydDamageableQuery.HasComp(mobUid))
        {
            var armorPen = Math.Clamp((decksFallen - 1) * 5f, 0f, 25f);
            Span<OxydDamage> damages =
            [
                new OxydDamage(
                    OxydDamageType.Blunt,
                    [new OxydDamageEntry(totalDamage, armorPen)]),
            ];

            _oxydDamage.TryApplyDamage(
                mobUid,
                damages,
                OxydLimb.All,
                OxydMultiLimbMode.SplitEqually,
                origin: mobUid,
                source: mobUid);
        }
        else if (_damageableQuery.HasComp(mobUid) &&
                 _proto.TryIndex(BluntDamageType, out var bluntProto))
        {
            var spec = new DamageSpecifier(bluntProto, totalDamage);
            _damageable.TryChangeDamage(mobUid, spec, origin: mobUid);
        }

        var stunSeconds = Math.Clamp(0.75f + 1.25f * (decksFallen - 1), 0.75f, 5.0f);
        _stun.TryUpdateParalyzeDuration(mobUid, TimeSpan.FromSeconds(stunSeconds), visualized: true);

        _audio.PlayPvs(_mobFallLandSound, mobUid, AudioParams.Default.WithVariation(0.15f));

        var popupType = decksFallen >= 3
            ? PopupType.LargeCaution
            : decksFallen >= 2
                ? PopupType.MediumCaution
                : PopupType.SmallCaution;

        _popup.PopupEntity(
            decksFallen >= 2
                ? $"{Name(mobUid)} slams hard into the deck below!"
                : $"{Name(mobUid)} hits the deck below!",
            mobUid,
            popupType);
    }
}
