using Content.Shared._Oxyd.Limbs;
using Robust.Shared.GameStates;
using Robust.Shared.Serialization;

namespace Content.Shared._Oxyd.Damage;

[DataDefinition, Serializable, NetSerializable]
public sealed partial class OxydLimbDamageState
{
    [DataField]
    public Dictionary<OxydDamageType, float> Damage = new();

    public float Total;

    public OxydLimbDamageState Clone()
        => new()
        {
            Damage = new Dictionary<OxydDamageType, float>(Damage),
            Total = Total,
        };
}

[Serializable, NetSerializable]
public sealed class OxydDamageableComponentState : IComponentState
{
    public bool UsesLimbs;
    public OxydLimb ValidLimbs;
    public OxydLimb FallbackLimb;
    public OxydDamageType AllowedDamageTypes;
    public Dictionary<OxydLimb, OxydLimbDamageState> Limbs = new();
    public float TotalDamage;
}

[RegisterComponent, NetworkedComponent]
public sealed partial class OxydDamageableComponent : Component
{
    [DataField]
    public bool UsesLimbs = true;

    [DataField]
    public OxydLimb ValidLimbs = OxydLimb.All;

    [DataField]
    public OxydLimb FallbackLimb = OxydLimb.Chest;

    [DataField]
    public OxydDamageType AllowedDamageTypes = OxydDamageType.All;

    [DataField]
    public Dictionary<OxydLimb, OxydLimbDamageState> Limbs = new();

    [ViewVariables]
    public float TotalDamage;
}
