using Content.Shared.Chemistry.Reagent;
using Robust.Shared.Prototypes;

namespace Content.Shared._Oxyd.Objectives;

/// <summary>
/// This is used for...
/// </summary>
[RegisterComponent]
public sealed partial class MetabolizeReagentObjectiveComponent : Component
{
    [DataField]
    public List<ProtoId<ReagentPrototype>> reagents = new();
    [DataField]
    public int metabolizeTimes = 15;
    [ViewVariables]
    public int metabolized = 0;

    [ViewVariables]
    public EntityUid? TrackedEntity;
}

[RegisterComponent]
public sealed partial class MetabolizeReagentObjectiveTrackerComponent : Component
{
    public List<Entity<MetabolizeReagentObjectiveComponent>> origin = new();
}
