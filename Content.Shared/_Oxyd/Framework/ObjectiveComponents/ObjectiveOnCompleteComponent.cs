using Content.Shared.Mind;

namespace Content.Shared._Oxyd.Framework.Objectives;

/// <summary>
/// Monitors an objective and raises a completion event once it reaches full progress.
/// </summary>
[RegisterComponent]
public sealed partial class ObjectiveEventOnCompleteComponent : Component
{
    [ViewVariables]
    public Entity<MindComponent> Mind;
}

/// <summary>
/// Grants a sanity rest reward when the attached objective completes.
/// </summary>
[RegisterComponent]
public sealed partial class ObjectiveGiveRestComponent : Component
{
    [DataField("mod")]
    public float Mod = 1f;

    [DataField("baseG")]
    public int BaseGain = 2;

    [DataField("topG")]
    public int TopGain = 10;
}

/// <summary>
/// Grants sanity insight when the attached objective completes.
/// </summary>
[RegisterComponent]
public sealed partial class ObjectiveGiveInsightComponent : Component
{
    [DataField]
    public float Amount = 0f;
}
