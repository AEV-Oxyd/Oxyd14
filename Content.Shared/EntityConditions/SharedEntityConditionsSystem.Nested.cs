using Robust.Shared.Prototypes;

namespace Content.Shared.EntityConditions;

/// <summary>
/// Entity condition API counterpart using <see cref="EntityConditionPrototype"/> instead of <see cref="EntityCondition"/>.
/// </summary>
public sealed partial class SharedEntityConditionsSystem
{
    /// <summary>
    /// <c>TryCondition</c> overload that uses a <see cref="EntityConditionPrototype"/> instead of <see cref="EntityCondition"/>.
    /// </summary>
    /// <param name="sourceEnt">An optional "source entity" which is checking the condition on the entity this is being raised to.</param>
    public bool TryCondition(EntityUid target, [ForbidLiteral] ProtoId<EntityConditionPrototype> id, EntityUid? sourceEnt = null)
    {
        var proto = ProtoMan.Index(id);
        return TryCondition(target, proto.Condition, sourceEnt);
    }
}
