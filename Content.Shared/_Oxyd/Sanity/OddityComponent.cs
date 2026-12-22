using Content.Shared._Oxyd.Skills;
using Robust.Shared.Prototypes;

namespace Content.Shared._Oxyd.Sanity;

/// <summary>
/// Marks an entity as an oddity that grants skill points when focused during sanity resting.
/// </summary>
[RegisterComponent]
public sealed partial class OddityComponent : Component
{
    [DataField]
    public Dictionary<ProtoId<SkillPrototype>, int> Giving = new();
}
