namespace Content.Shared._Oxyd.ZLevels.Events;

/// <summary>
/// Raised whenever a <see cref="Content.Shared._Oxyd.ZLevels.Components.ZNetworkRiserComponent"/>
/// is added, removed, anchored, unanchored, or toggled intact/cut, notifying routing systems
/// to recompute cross-deck fiber topology and validate active routes.
/// </summary>
[ByRefEvent]
public readonly record struct ZNetworkRiserTopologyChangedEvent(
    EntityUid GridUid,
    EntityUid? AssemblyUid);
