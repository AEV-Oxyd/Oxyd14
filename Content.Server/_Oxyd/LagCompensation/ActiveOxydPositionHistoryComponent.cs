namespace Content.Server._Oxyd.LagCompensation;

/// <summary>
/// Active Component marker attached only while a lag-compensated entity is live in world space
/// (not paused, not in a container, not in Nullspace).
/// </summary>
[RegisterComponent]
public sealed partial class ActiveOxydPositionHistoryComponent : Component;
