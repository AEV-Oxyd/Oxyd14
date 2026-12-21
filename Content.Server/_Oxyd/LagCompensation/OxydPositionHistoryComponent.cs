using Content.Shared._Oxyd.Framework.Collections;

namespace Content.Server._Oxyd.LagCompensation;

[RegisterComponent]
public sealed partial class OxydPositionHistoryComponent : Component
{
    public TickRollingDictionary<EntityPhysicsSnapshot> TickHistory = new(24);
    public FixtureSnapshot[] CachedFixtures = Array.Empty<FixtureSnapshot>();
    public Box2 CachedLocalAabb;
    public int CachedFixtureHash;
}
