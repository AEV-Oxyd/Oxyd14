using Content.Shared._Oxyd.Framework.Collections;

namespace Content.Server._Oxyd.Guns;

/// <summary>
/// Server-only bounded mapping from a shooter's monotonic <c>ClientProjectileId</c> to the
/// authoritative server bullet <see cref="EntityUid"/>. Eliminates global system dictionaries.
/// </summary>
[RegisterComponent]
public sealed partial class ServerOxydShooterProjectilesComponent : Component
{
    public RollingDictionary<uint, EntityUid> Projectiles = new(128);
}
