namespace Content.Shared._Oxyd.Sanity;

/// <summary>
/// Raised locally on an oddity entity when a player uses it to gain skills.
/// </summary>
[ByRefEvent]
public readonly record struct OddityUsedEvent(EntityUid User);
