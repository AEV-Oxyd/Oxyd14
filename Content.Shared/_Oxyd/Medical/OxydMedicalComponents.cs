using Content.Shared.Body;
using Content.Shared.EntityEffects;
using Robust.Shared.Audio;
using Robust.Shared.GameStates;
using Robust.Shared.Prototypes;
using Robust.Shared.Serialization;

namespace Content.Shared._Oxyd.Medical;

/// <summary>Time at which the mob entered the Dead state (Eris timeofdeath). Added on death and
/// removed on revive; a missing record is treated as "unknown -> allow" by the resuscitator.</summary>
[RegisterComponent, AutoGenerateComponentPause]
public sealed partial class OxydTimeOfDeathComponent : Component
{
    [AutoPausedField]
    public TimeSpan DiedAt;
}

/// <summary>
/// Threshold-keyed <see cref="EntityEffect"/> profile for Nervous System Accumulation (Eris NSA).
/// Keys are ratios of the mob's effective threshold (<c>1.0</c> = threshold crossed).
/// </summary>
[Prototype]
public sealed partial class OxydNsaProfilePrototype : IPrototype
{
    [IdDataField]
    public string ID { get; private set; } = default!;

    /// <summary>Effects applied once when the mob's NSA ratio rises across each threshold key.</summary>
    [DataField]
    public Dictionary<float, EntityEffect[]> OnsetEffects = new();

    /// <summary>Effects applied periodically (while <see cref="OxydActiveNsaComponent"/> is attached) when ratio exceeds each threshold key.</summary>
    [DataField]
    public Dictionary<float, EntityEffect[]> TickEffects = new();
}

/// <summary>
/// Nervous System Accumulation (Eris NSA). <see cref="Current"/> is recalculated event-driven
/// when bloodstream reagents change (never rebuilt on idle ticks). Threshold effects are
/// configured via <see cref="Profile"/> (<see cref="OxydNsaProfilePrototype"/>).
/// </summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState, AutoGenerateComponentPause]
public sealed partial class OxydNsaComponent : Component
{
    /// <summary>Eris: nerve_system_accumulation threshold at which overload ratio equals 1.0.</summary>
    [DataField, AutoNetworkedField]
    public float Threshold = 100f;

    /// <summary>Current NSA load (recomputed when bloodstream reagents change).</summary>
    [DataField, AutoNetworkedField]
    public float Current;

    /// <summary>Temporary threshold bonus from detox nanites/drugs (Eris "tolerance").</summary>
    [DataField, AutoNetworkedField]
    public float ToleranceBonus;

    [DataField, AutoNetworkedField]
    public TimeSpan ToleranceUntil;

    /// <summary>Prototype defining threshold-to-<see cref="EntityEffect"/> dictionaries for onset and periodic overload effects.</summary>
    [DataField]
    public ProtoId<OxydNsaProfilePrototype> Profile = "Default";

    /// <summary>Seconds between periodic tick-effect applications while actively above a tick threshold.</summary>
    [DataField]
    public float UpdateInterval = 1f;

    /// <summary>Last observed threshold ratio used to detect upward threshold crossings.</summary>
    [ViewVariables]
    public float LastRatio;

    [AutoPausedField]
    public TimeSpan NextUpdate;
}

/// <summary>Active marker attached only while a mob is above an NSA tick threshold or has unexpired tolerance.</summary>
[RegisterComponent]
public sealed partial class OxydActiveNsaComponent : Component;

/// <summary>Active marker attached only while a mob has active manifested medical side effects.</summary>
[RegisterComponent]
public sealed partial class OxydActiveSideEffectsComponent : Component;

/// <summary>Active marker attached while a sleeper has an open UI or active dialysis.</summary>
[RegisterComponent]
public sealed partial class OxydActiveSleeperComponent : Component;

/// <summary>Active marker attached while an autodoc is actively operating.</summary>
[RegisterComponent]
public sealed partial class OxydActiveAutodocComponent : Component;

/// <summary>Active marker attached while a centrifuge or electrolyzer is spinning.</summary>
[RegisterComponent]
public sealed partial class OxydActiveChemProcessorComponent : Component;

/// <summary>Active marker attached to a body at risk of anoxic/brain organ death.</summary>
[RegisterComponent]
public sealed partial class OxydActiveOrganDeathComponent : Component;

/// <summary>Active marker attached to an organ with active bleeding or splinted fracture healing.</summary>
[RegisterComponent]
public sealed partial class OxydActiveWoundComponent : Component;

/// <summary>Active marker attached to an inflamed appendix.</summary>
[RegisterComponent]
public sealed partial class OxydActiveAppendixComponent : Component;

/// <summary>Sleeper: stasis bed with a fixed injection menu pulling from internal chemical storage
/// (Eris Sleeper.dm). Bed occupancy uses the standard machine container; chems are pulled from
/// the sleeper's internal reservoir into the occupant's bloodstream.</summary>
[RegisterComponent]
public sealed partial class OxydSleeperComponent : Component
{
    public static readonly string BodyContainerId = "oxyd_sleeper_body";
    public static readonly string BeakerContainerId = "oxyd_sleeper_beaker";
    public static readonly string StorageSolutionName = "oxyd_sleeper_storage";

    /// <summary>Eris sleeper chem menu (6 slots).</summary>
    [DataField]
    public List<OxydSleeperChemEntry> Chems = new();

    /// <summary>Ensures an occupant (Eris checks stat(CONSCIOUS) for injection warnings).</summary>
    [DataField]
    public float MaxChemInPatient = 50f;

    /// <summary>Eris dialysis (Sleeper.dm filtering): while on, every tick moves DialysisRate
    /// units of each bloodstream reagent into the loaded beaker. Requires an occupant and a
    /// beaker; auto-stops when the beaker fills or is removed.</summary>
    [DataField]
    public float DialysisRate = 3f;

    /// <summary>Whether dialysis is currently running (Eris `filtering`).</summary>
    public bool Filtering;
}

[DataDefinition, Serializable, NetSerializable]
public sealed partial class OxydSleeperChemEntry
{
    [DataField(required: true)]
    public string Reagent = string.Empty;

    [DataField]
    public string? Name;

    [DataField]
    public float Dose = 10f;

    /// <summary>Max units in the patient before the button disables (Eris stasis chems cap).</summary>
    [DataField]
    public float MaxInPatient = 50f;
}

/// <summary>Autodoc: automatic surgeon pod (Eris machinery/autodoc.dm + surgery/autodoc.dm's
/// capitalist_autodoc). Scan builds patchnotes of detected problems; the user toggles operations
/// per organ, pays in inserted credits, and the pod processes them one operation per step.
/// Eris charges personal bank accounts; SS14 has no per-person banking, so the balance is
/// physical SpaceCash inserted into the machine's credit slot.</summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
public sealed partial class OxydAutodocComponent : Component
{
    public static readonly string BodyContainerId = "oxyd_autodoc_body";
    public static readonly string CreditsContainerId = "oxyd_autodoc_credits";

    /// <summary>Seconds per operation tick (Eris capitalist processing_speed = 20s; shortened
    /// for SS14 round pacing).</summary>
    [DataField]
    public float StepDuration = 8f;

    /// <summary>Damage healed / units pumped per operation tick (Eris damage_heal_amount).</summary>
    [DataField]
    public float HealPerTick = 20f;

    /// <summary>Bloodstream units purged per dialysis tick (Eris AUTODOC_DIALYSIS_AMOUNT).</summary>
    [DataField]
    public float DialysisPerTick = 5f;

    /// <summary>Eris cost defines (surgery/autodoc.dm).</summary>
    [DataField]
    public int ScanCost = 200;

    [DataField]
    public Dictionary<OxydAutodocOp, int> OpCosts = new()
    {
        [OxydAutodocOp.Damage] = 800,
        [OxydAutodocOp.Shrapnel] = 1000,
        [OxydAutodocOp.Fracture] = 1200,
        [OxydAutodocOp.OpenWounds] = 600,
        [OxydAutodocOp.InternalWounds] = 1200,
        [OxydAutodocOp.Blood] = 800,
        [OxydAutodocOp.Toxin] = 600,
        [OxydAutodocOp.Dialysis] = 1000,
    };

    /// <summary>Whether the pod is mid-procedure (named to avoid hiding
    /// <see cref="Component.Running"/>).</summary>
    [DataField, AutoNetworkedField]
    public bool Operating;

    /// <summary>Current scan results; Organ == null is the global toxnote.</summary>
    public List<OxydAutodocPatchnote> Notes = new();

    /// <summary>Ops selected when the run started (progress denominator).</summary>
    public int OpsTotal;

    public TimeSpan NextOpTime;
}

/// <summary>One Eris autodoc_patchnote: operations detected (Scanned) and selected (Picked)
/// on a single organ — or globally when Organ is null.</summary>
public sealed class OxydAutodocPatchnote
{
    public EntityUid? Organ;
    public HashSet<OxydAutodocOp> Scanned = new();
    public HashSet<OxydAutodocOp> Picked = new();
}

/// <summary>Centrifuge/electrolyzer (Eris machinery/centrifuge.dm, electrolyzer.dm).</summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
public sealed partial class OxydChemProcessorComponent : Component
{
    public static readonly string MainBeakerId = "oxyd_processor_main";
    public static readonly string SepBeakerIdPrefix = "oxyd_processor_sep_";
    public const int SeparationBeakerCount = 3;

    [DataField]
    public OxydChemProcessorMode Mode = OxydChemProcessorMode.Centrifuge;

    [DataField, AutoNetworkedField]
    public bool Working;

    /// <summary>Server-side throttle for pushing UI state while a centrifuge spin is running.</summary>
    public TimeSpan NextStatePush;

    /// <summary>Eris electrolyzer: when on, restarts the work cycle automatically
    /// while there is still a decomposable reagent in the main beaker.</summary>
    [DataField, AutoNetworkedField]
    public bool Continuous;

    [DataField]
    public float WorkDuration = 5f;

    public TimeSpan WorkEnd;
}

/// <summary>IV drip (Eris machinery/iv_drip.dm): transfers blood between patient and attached beaker/bloodpack.</summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState, AutoGenerateComponentPause]
public sealed partial class OxydIvDripComponent : Component
{
    public static readonly string BeakerContainerId = "oxyd_iv_beaker";

    /// <summary>Eris "Set IV transfer amount" verb: cycles through these units-per-tick values.</summary>
    public static readonly float[] TransferRates = { 1f, 3f, 5f, 8f, 10f };

    [DataField, AutoNetworkedField]
    public float TransferPerTick = 5f;

    [DataField]
    public float TickInterval = 2f;

    /// <summary>Seconds the attach do-after takes (Eris attach has no delay; SS14
    /// injections require one, like <see cref="Content.Shared.Chemistry.Components.InjectorComponent"/>).</summary>
    [DataField]
    public float AttachDelay = 2f;

    [AutoPausedField]
    public TimeSpan NextTick;

    /// <summary>Whether to draw blood out of the patient instead of injecting.</summary>
    [DataField, AutoNetworkedField]
    public bool DrainMode;

    /// <summary>Whether the IV stand is wheeled on rollers and follows the attached target.</summary>
    [DataField]
    public bool OnRollers = true;
}

/// <summary>Present on an IV drip only while a line is attached — keeps the
/// per-tick update off idle drips and records who attached it.</summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
public sealed partial class OxydActiveIvDripComponent : Component
{
    /// <summary>Patient entity the line runs to.</summary>
    [DataField, AutoNetworkedField]
    public NetEntity AttachedTo;

    /// <summary>User who attached the line (admin-log/consent trail).</summary>
    [DataField, AutoNetworkedField]
    public NetEntity AttachedBy;
}

/// <summary>Present on a patient (or their buckled rollerbed) while an IV drip is attached,
/// enabling event-driven roller following on MoveEvent.</summary>
[RegisterComponent]
public sealed partial class OxydIvAttachedTargetComponent : Component
{
    public HashSet<EntityUid> Drips = new();
}

/// <summary>Stasis bag (Eris stasis_bag.dm): one-use bodybag that halts a patient's deterioration.</summary>
[RegisterComponent, NetworkedComponent]
public sealed partial class OxydStasisBagComponent : Component
{
    public static readonly string BodyContainerId = "oxyd_stasis_body";

    /// <summary>Eris: bags are non-reusable.</summary>
    [DataField]
    public bool OneUse = true;

    /// <summary>Server-side: set once the bag has been opened — Eris leaves a
    /// spent (used) bag behind instead of deleting it.</summary>
    public bool Used;
}

/// <summary>Flag on the patient inside a stasis bag while folded in.</summary>
[RegisterComponent, NetworkedComponent]
public sealed partial class OxydInStasisComponent : Component
{
}

/// <summary>Surgical operating table (Eris operating_table) marker for flavor/bonus hooks.</summary>
[RegisterComponent, NetworkedComponent]
public sealed partial class OxydOperatingTableComponent : Component
{
}

/// <summary>Organ preservation container (Eris organ_freezer) – slows organ damage while inside.</summary>
[RegisterComponent, NetworkedComponent]
public sealed partial class OxydOrganFreezerComponent : Component
{
}

/// <summary>
/// Marks a container/entity that suspends organ decay for organs stored inside
/// (Eris is_in_stasis: organ_freezer, cryobag, smartfridge...).
/// </summary>
[RegisterComponent, NetworkedComponent]
public sealed partial class OxydOrganStasisComponent : Component
{
}

/// <summary>A reusable morgue tray marker.</summary>
[RegisterComponent, NetworkedComponent]
public sealed partial class OxydMorgueTrayComponent : Component
{
}

/// <summary>Marker on the Eris-style scanner item (health analyzer sprite w/ organ table).
/// Referenced by item prototypes, so it lives in Shared.</summary>
[RegisterComponent]
public sealed partial class OxydScannerItemComponent : Component
{
}

/// <summary>Eris adv_med.dm bodyscanner: powered pod that swallows one living
/// patient (self-enter or dragged in) so they can be scanned while inside.</summary>
[RegisterComponent]
public sealed partial class OxydScannerPodComponent : Component
{
    public static readonly string OccupantContainerId = "oxyd_scanner_occupant";
}

/// <summary>Eris appendix.dm: spontaneous appendicitis - inflamed counter ticks
/// up while inside a body, escalating pain/vomit until the organ is removed
/// or ruptures. Inflamed is a counter, not a boolean.</summary>
[RegisterComponent]
public sealed partial class OxydAppendixComponent : Component
{
    /// <summary>Seconds of inflammation elapsed (Eris inflamed counter, 1/lifetick).</summary>
    public float Inflamed;
}

/// <summary>Autopsy scanner (Eris objects/items/weapons/autopsy.dm): handheld item used
/// on a cadaver; after a scan it prints a paper autopsy report with the body's wounds
/// and bloodstream contents.</summary>
[RegisterComponent]
public sealed partial class OxydAutopsyScannerComponent : Component
{
    /// <summary>Seconds the post-mortem scan takes. Eris scans one limb at a time; the
    /// SS14 report samples the whole body in a single pass.</summary>
    [DataField]
    public float ScanDelay = 4f;
}

/// <summary>Mass spectrometer (Eris devices/scanners/mass_scpectrometer.dm): handheld
/// scanner that prints the reagent mix of a container or a patient's bloodstream.</summary>
[RegisterComponent]
public sealed partial class OxydMassSpectrometerComponent : Component
{
    /// <summary>Eris `details`: the advanced model also reports reagent amounts.</summary>
    [DataField]
    public bool Detailed;
}

/// <summary>Operating computer (Eris machinery/computer/Operating.dm): console showing the
/// vitals of the patient buckled to a device-linked operating table.</summary>
[RegisterComponent]
public sealed partial class OxydOperatingComputerComponent : Component
{
}

/// <summary>Eris zone_sel / mob.targeted_organ: the body zone a mob aims attacks
/// at. Stored as an external organ category id — the ten external categories
/// double as Eris's BP_* hit zones. <see cref="Content.Server._Oxyd.Medical.OxydWoundSystem"/>
/// attributes incoming damage to the attacker's zone instead of picking an
/// organ at random.</summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
public sealed partial class OxydBodyTargetingComponent : Component
{
    /// <summary>Organ category the mob is aiming at (Eris targeted_organ zone).</summary>
    [DataField, AutoNetworkedField]
    public ProtoId<OrganCategoryPrototype> TargetedZone = "Torso";
}

/// <summary>Eris true death: the brain organ was destroyed. Server-only marker
/// that blocks resuscitation — a true-dead mob stays dead.</summary>
[RegisterComponent]
public sealed partial class OxydTrueDeathComponent : Component
{
}
