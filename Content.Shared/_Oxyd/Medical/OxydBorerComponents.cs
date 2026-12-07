using Content.Shared.Chemistry.Reagent;
using Content.Shared.Damage.Prototypes;
using Content.Shared.DoAfter;
using Content.Shared.Inventory;
using Content.Shared.Nutrition.Prototypes;
using Robust.Shared.Containers;
using Robust.Shared.GameStates;
using Robust.Shared.Prototypes;
using Robust.Shared.Serialization;

namespace Content.Shared._Oxyd.Medical;

/// <summary>
/// Eris cortical borer (mob/living/simple_animal/borer). A small sluglike parasite that
/// infests a humanoid through the ear canal and lives in a container inside the host.
/// Chemical regeneration and spending are driven by <see cref="Content.Shared.Nutrition.Components.SatiationComponent"/>
/// (<c>Chemicals</c> type); evolution tiers and reagents live in <see cref="OxydBorerEvolutionPrototype"/>;
/// hiding uses the generalized <see cref="Content.Shared._Oxyd.Mobs.OxydMobHideComponent"/>.
/// </summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState, AutoGenerateComponentPause]
public sealed partial class OxydBorerComponent : Component
{
    /// <summary>Prototype defining base reagents, evolution tiers, and per-tier chemical satiation caps/rates.</summary>
    [DataField]
    public ProtoId<OxydBorerEvolutionPrototype> Evolution = "Default";

    /// <summary>Brute healed per second while inside a host (Eris adjustBruteLoss(-1) per Life).</summary>
    [DataField]
    public float HostRegenBrutePerSecond = 1f;

    /// <summary>Damage type the host regen heals (Eris adjustBruteLoss(-1) — Brute group).</summary>
    [DataField]
    public ProtoId<DamageTypePrototype> HostRegenDamageType = "Blunt";

    /// <summary>Current host the borer is nested inside.</summary>
    [DataField, AutoNetworkedField]
    public EntityUid? Host;

    /// <summary>Sugar in the host's blood makes the borer docile (Eris process_host).</summary>
    [DataField, AutoNetworkedField]
    public bool Docile;

    [DataField, AutoNetworkedField]
    public bool HasReproduced;

    /// <summary>Chemical cost of one secretion (Eris chemicals -= 50 -> 10u reagent).</summary>
    [DataField]
    public float SecreteCost = 50f;

    /// <summary>Units of reagent pushed into the host bloodstream per secretion.</summary>
    [DataField]
    public float SecreteAmount = 10f;

    /// <summary>Chemical cost of Paralyze Victim (Eris chemicals -= 10).</summary>
    [DataField]
    public float ParalyzeCost = 10f;

    /// <summary>Paralysis duration at level 0 (Eris 10 + level*2).</summary>
    [DataField]
    public TimeSpan ParalyzeDuration = TimeSpan.FromSeconds(10);

    /// <summary>Eris one-minute dominate cooldown.</summary>
    [DataField]
    public TimeSpan ParalyzeCooldown = TimeSpan.FromMinutes(1);

    /// <summary>Time of last paralyze use (Eris used_dominate).</summary>
    [DataField, AutoNetworkedField]
    public TimeSpan LastParalyze = TimeSpan.Zero;

    /// <summary>Base infestation duration before <see cref="GetInfestDelayEvent"/> modifiers (Eris 2.5s).</summary>
    [DataField]
    public TimeSpan InfestDelay = TimeSpan.FromSeconds(2.5);

    /// <summary>Eris release_host channel (spawn(100) ~= 10s).</summary>
    [DataField]
    public TimeSpan ReleaseDelay = TimeSpan.FromSeconds(10);

    /// <summary>Fraction of the in-host chemical pool needed to reproduce (Eris 75%).</summary>
    [DataField]
    public float ReproduceFraction = 0.75f;

    /// <summary>Borer prototype spawned by Reproduce.</summary>
    [DataField]
    public EntProtoId ReproducePrototype = "OxydBorer";

    /// <summary>Seconds between nested brute-regen ticks.</summary>
    [DataField]
    public float UpdateInterval = 1f;

    [ViewVariables, AutoPausedField]
    public TimeSpan NextUpdate;

    // ------------------------------------------------------------------
    // Assume control (Eris assume_control / detach / release_control)
    // ------------------------------------------------------------------

    /// <summary>Eris `controlling`: the borer's mind currently drives the host body.</summary>
    [DataField, AutoNetworkedField]
    public bool Controlling;

    /// <summary>The captive-brain entity inside this borer holding the host's mind
    /// while <see cref="Controlling"/> (Eris `host_brain`).</summary>
    [DataField, AutoNetworkedField]
    public EntityUid? HostBrain;

    /// <summary>Container inside the borer entity that holds the captive brain.</summary>
    public const string CaptiveContainerId = "oxyd_borer_captive";

    [ViewVariables]
    public Container CaptiveContainer = default!;

    /// <summary>Eris assume_control channel: 30s.</summary>
    [DataField]
    public TimeSpan AssumeControlDelay = TimeSpan.FromSeconds(30);

    /// <summary>Prototype of the captive-brain entity spawned while controlling.</summary>
    [DataField]
    public EntProtoId CaptiveBrainPrototype = "OxydBorerCaptiveBrain";

    /// <summary>Captive-mind resist channel bounds (Eris rand(25s, 30s)).</summary>
    [DataField]
    public TimeSpan ResistMinDelay = TimeSpan.FromSeconds(25);

    [DataField]
    public TimeSpan ResistMaxDelay = TimeSpan.FromSeconds(30);

    // ------------------------------------------------------------------
    // Mind read/write side-effects (Eris read_mind/write_mind)
    // ------------------------------------------------------------------

    [DataField]
    public float ReadMindDamage = 6f;

    [DataField]
    public float WriteMindDamage = 3f;

    [DataField]
    public TimeSpan MindEffectDuration = TimeSpan.FromSeconds(10);

    // ------------------------------------------------------------------
    // Evolution (Eris borer_exp / borer_level / level_up)
    // ------------------------------------------------------------------

    [DataField, AutoNetworkedField]
    public int BorerExp;

    [DataField, AutoNetworkedField]
    public int BorerLevel;

    /// <summary>Mind-attack damage type (Eris brainloss).</summary>
    [DataField]
    public ProtoId<DamageTypePrototype> CellularDamage = "Cellular";

    /// <summary>Exp awarded by Reproduce on a humanoid host (Eris borer_add_exp(25)).</summary>
    [DataField]
    public int ReproduceExp = 25;

    [DataField]
    public int ReadMindExp = 10;

    [DataField]
    public int WriteMindExp = 5;
}

/// <summary>Active marker attached only while a borer is nested inside a host (Active Component pattern).</summary>
[RegisterComponent]
public sealed partial class OxydActiveNestedBorerComponent : Component;

/// <summary>
/// Optional component for helmets, implants, or gear that modifies or blocks parasitic infestation
/// via <see cref="GetInfestDelayEvent"/>.
/// </summary>
[RegisterComponent]
public sealed partial class OxydInfestProtectionComponent : Component
{
    /// <summary>Multiplier applied to infestation channel time when worn/attached.</summary>
    [DataField]
    public float DelayMultiplier = 3f;

    /// <summary>When true, infestation is blocked outright.</summary>
    [DataField]
    public bool Block;

    /// <summary>Optional localization key shown to the borer when blocked or slowed.</summary>
    [DataField]
    public LocId? Notice;
}

/// <summary>
/// Event raised on a prospective host and relayed across worn head-slot gear so implants, traits,
/// and headgear dynamically adjust infestation duration or block infestation entirely.
/// </summary>
[ByRefEvent]
public record struct GetInfestDelayEvent(
    EntityUid Borer,
    EntityUid Host,
    TimeSpan Delay,
    bool Blocked = false,
    LocId? BlockPopup = null,
    bool ShowImplantNotice = false,
    bool HeadgearHandled = false) : IInventoryRelayEvent
{
    public SlotFlags TargetSlots => SlotFlags.HEAD;
}

/// <summary>Prototype defining cortical borer starting reagents, evolution tiers, and per-tier satiation profiles.</summary>
[Prototype]
public sealed partial class OxydBorerEvolutionPrototype : IPrototype
{
    [IdDataField]
    public string ID { get; private set; } = default!;

    /// <summary>Level-0 satiation prototype while roaming outside a host.</summary>
    [DataField(required: true)]
    public ProtoId<SatiationPrototype> BaseOutSatiation;

    /// <summary>Level-0 satiation prototype while nested inside a host.</summary>
    [DataField(required: true)]
    public ProtoId<SatiationPrototype> BaseInHostSatiation;

    /// <summary>Level-0 secretable reagents (Eris <c>produced_reagents</c>).</summary>
    [DataField]
    public List<ProtoId<ReagentPrototype>> BaseReagents = new();

    /// <summary>Ordered evolution tiers (index 0 unlocks at level 1, etc.).</summary>
    [DataField]
    public List<BorerLevel> Levels = new();
}

/// <summary>One evolution tier in <see cref="OxydBorerEvolutionPrototype.Levels"/>.</summary>
[DataDefinition]
public sealed partial class BorerLevel
{
    /// <summary>BorerExp needed to reach this tier (Eris BORER_EXP_LEVEL_n).</summary>
    [DataField(required: true)]
    public int Threshold;

    /// <summary>Reagents unlocked on reaching this tier (Eris added_reagents).</summary>
    [DataField]
    public List<ProtoId<ReagentPrototype>> Reagents = new();

    /// <summary>Out-of-host satiation prototype unlocked at this tier.</summary>
    [DataField(required: true)]
    public ProtoId<SatiationPrototype> OutSatiation;

    /// <summary>In-host satiation prototype unlocked at this tier.</summary>
    [DataField(required: true)]
    public ProtoId<SatiationPrototype> InHostSatiation;
}

/// <summary>The captive mind: an entity inside the borer's container holding the host's
/// mind while the borer controls the host body (Eris /mob/living/captive_brain).</summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
public sealed partial class OxydBorerCaptiveComponent : Component
{
    [DataField, AutoNetworkedField]
    public EntityUid? Host;

    [DataField, AutoNetworkedField]
    public EntityUid? Borer;
}

/// <summary>Marks a mob hosting a cortical borer; the borer entity lives in
/// <see cref="BorerContainer"/> inside this entity (Eris head.implants).</summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
public sealed partial class OxydBorerHostComponent : Component
{
    public const string BorerContainerId = "oxyd_borer_host";

    [DataField, AutoNetworkedField]
    public EntityUid? Borer;

    [ViewVariables]
    public Container BorerContainer = default!;
}

[Serializable, NetSerializable]
public sealed partial class OxydBorerInfestDoAfterEvent : SimpleDoAfterEvent;

[Serializable, NetSerializable]
public sealed partial class OxydBorerReleaseDoAfterEvent : SimpleDoAfterEvent;

[Serializable, NetSerializable]
public sealed partial class OxydBorerAssumeControlDoAfterEvent : SimpleDoAfterEvent;

[Serializable, NetSerializable]
public sealed partial class OxydBorerResistDoAfterEvent : SimpleDoAfterEvent;
