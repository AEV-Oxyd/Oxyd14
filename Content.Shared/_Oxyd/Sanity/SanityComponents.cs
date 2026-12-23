using Content.Shared.EntityEffects;
using Robust.Shared.GameStates;
using Robust.Shared.Prototypes;
using Robust.Shared.Serialization;

namespace Content.Shared._Oxyd.Sanity;

/// <summary>
/// Categorizes the source of a sanity delta so per-source multipliers, caps, and insight conversion can be applied.
/// </summary>
public enum SanitySource : byte
{
    Environmental = 0,
    Witness = 1,
    Actor = 2,
    Chemical = 3,
    Mental = 4,
    Belief = 5,
}

/// <summary>
/// Per-source configuration controlling how sanity deltas of a given <see cref="SanitySource"/> behave.
/// </summary>
[DataRecord, Serializable, NetSerializable]
public partial record struct SanityModifier()
{
    public const float DefaultDamageToInsight = 0.05f;
    public const float DefaultDeltaMult = 1f;
    public const float DefaultDamageCap = 0f;

    public static readonly SanityModifier Default = new();

    /// <summary>
    /// Ratio of sanity damage converted into insight.
    /// </summary>
    [DataField]
    public float DamageToInsight = DefaultDamageToInsight;

    /// <summary>
    /// Multiplier applied to incoming sanity deltas from this source.
    /// </summary>
    [DataField]
    public float DeltaMult = DefaultDeltaMult;

    /// <summary>
    /// Floor below which negative deltas from this source cannot reduce sanity.
    /// </summary>
    [DataField]
    public float DamageCap = DefaultDamageCap;
}

/// <summary>
/// Tracks an entity's sanity, accumulated insight, resting desires, and per-source sanity modifiers.
/// </summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState(true, true)]
public sealed partial class SanityComponent : Component
{
    [DataField, ViewVariables(VVAccess.ReadWrite), AutoNetworkedField]
    public float Sanity = 100f;

    [DataField, ViewVariables(VVAccess.ReadWrite), AutoNetworkedField]
    public float MaxSanity = 100f;

    [DataField, ViewVariables(VVAccess.ReadWrite), AutoNetworkedField]
    public float MinSanity = 0f;

    [DataField]
    public Dictionary<SanitySource, SanityModifier> Modifiers = new();

    [DataField, ViewVariables(VVAccess.ReadWrite), AutoNetworkedField]
    public float Insight = 0f;

    [DataField, ViewVariables(VVAccess.ReadWrite), AutoNetworkedField]
    public int RestAccumulated = 0;

    [DataField, ViewVariables(VVAccess.ReadWrite), AutoNetworkedField]
    public int RestCompleted = 0;

    [ViewVariables]
    public EntityUid DesireId = EntityUid.Invalid;

    [ViewVariables, AutoNetworkedField]
    public float DesireProgress = 0f;

    [ViewVariables, AutoNetworkedField]
    public string DesireDescription = string.Empty;

    [ViewVariables]
    public Guid? ActiveRadialRequestId;

    [ViewVariables]
    public float LastNetworkedSanity = 100f;
}

public abstract partial class SanityInfluencerComponent : Component
{
    [DataField]
    public float SanityDelta = 1f;

    [DataField]
    public SanitySource SanityType = SanitySource.Environmental;
}

[RegisterComponent]
public sealed partial class InfluenceSanityOnViewComponent : SanityInfluencerComponent;

/// <summary>
/// Influences an entity's sanity when ingested/tasted.
/// </summary>
[RegisterComponent]
public sealed partial class InfluenceSanityOnTasteComponent : SanityInfluencerComponent;

/// <summary>
/// Entity effect that adjusts an entity's sanity (typically via reagent metabolism).
/// </summary>
public sealed partial class GiveSanityEffect : EntityEffectBase<GiveSanityEffect>
{
    [DataField]
    public float SanityDelta = 1f;

    [DataField]
    public SanitySource SanityType = SanitySource.Chemical;

    public override string EntityEffectGuidebookText(IPrototypeManager prototype, IEntitySystemManager entSys)
        => Loc.GetString("entity-effect-guidebook-give-sanity",
            ("chance", Probability),
            ("deltasign", MathF.Sign(SanityDelta)),
            ("amount", MathF.Abs(SanityDelta)));
}
