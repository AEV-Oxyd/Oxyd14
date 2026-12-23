using System.Numerics;
using Robust.Shared.Map;

namespace Content.Server._Oxyd.Guns;

/// <summary>
/// Server-only Active Component marker for in-flight projectiles requiring continuous anti-tunneling sweeps.
/// </summary>
[RegisterComponent]
public sealed partial class ActiveOxydProjectileComponent : Component
{
    public Vector2 LastWorldPos;
    public MapId MapId;
}
