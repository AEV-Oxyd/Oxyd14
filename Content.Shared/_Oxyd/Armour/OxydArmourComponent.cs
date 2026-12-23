using Robust.Shared.GameStates;
using Robust.Shared.Serialization;

namespace Content.Shared._Oxyd.Armour;

[Serializable, NetSerializable]
public sealed class OxydArmourComponentState : IComponentState
{
    public readonly float Health;
    public readonly float MaxHealth;
    public readonly OxydArmourNetRuntime Runtime;

    public OxydArmourComponentState(float health, float maxHealth, OxydArmourNetRuntime runtime)
    {
        Health = health;
        MaxHealth = maxHealth;
        Runtime = runtime;
    }
}

[RegisterComponent, NetworkedComponent]
public sealed partial class OxydArmourComponent : Component
{
    /// <summary>Piece-level max HP shared across all layers on this armor piece.</summary>
    [DataField]
    public float MaxHealth = 100f;

    /// <summary>Piece-level current HP (-1 sentinel initializes to MaxHealth on ComponentInit).</summary>
    [DataField]
    public float Health = -1f;

    /// <summary>Optional priority override within OxydDamageStage.Armour (0 = infer from slot).</summary>
    [DataField]
    public int LayerPriority;

    /// <summary>Authoring/save layer definitions (compiled into Runtime on init, cleared at runtime).</summary>
    [DataField("layers")]
    public List<OxydArmourLayerDefinition> Layers = new();

    /// <summary>Limb -> DamageType -> Reductions runtime armour form.</summary>
    [ViewVariables]
    public OxydArmourRuntime Runtime = new();

    /// <summary>
    /// Server-side non-networked bidirectional index (<c>layer -> mapped reductions</c> and
    /// <c>mapped reduction -> layer</c>) for fast local runtime updates without full-runtime iteration.
    /// </summary>
    [NonSerialized]
    public OxydArmourServerIndex? ServerIndex;
}
