using Content.Shared._Oxyd.Damage;

namespace Content.Shared._Oxyd.OxydGunSystem;

/// <summary>
/// Copy-on-write projectile damage component backed by <see cref="OxydDamageRef"/>.
/// Unmodified projectiles reference the shared <see cref="OxydDamagePrototype"/> with zero array allocation.
/// </summary>
[RegisterComponent]
public sealed partial class OxydProjectileApplyDamageComponent : Component
{
    [DataField("damage")]
    public OxydDamageRef Damage = new();
}
