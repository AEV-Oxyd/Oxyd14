using Content.Shared._Oxyd.Framework.Collections;
using Robust.Shared.Timing;

namespace Content.Server._Oxyd.LagCompensation;

[RegisterComponent]
public sealed partial class OxydPositionHistoryComponent : Component
{
    public TickRollingDictionary<EntityPhysicsSnapshot> TickHistory = new(24);
    public FixtureSnapshot[] CachedFixtures = Array.Empty<FixtureSnapshot>();
    public Box2 CachedLocalAabb;
    public bool CachedFixturesInitialized;
    public GameTick CachedFixtureModifiedTick;
    public int CachedFixtureCount;
}
