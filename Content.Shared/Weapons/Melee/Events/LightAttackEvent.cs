using Content.Shared._Oxyd.Limbs;
using Robust.Shared.Map;
using Robust.Shared.Serialization;

namespace Content.Shared.Weapons.Melee.Events;

/// <summary>
/// Raised when a light attack is made.
/// </summary>
[Serializable, NetSerializable]
public sealed class LightAttackEvent : AttackEvent
{
    public readonly NetEntity? Target;
    public readonly NetEntity Weapon;

    public LightAttackEvent(NetEntity? target, NetEntity weapon, NetCoordinates coordinates, OxydLimb targetLimbs = OxydLimb.Chest, OxydLimb usingLimbs = OxydLimb.Arms)
        : base(coordinates, targetLimbs, usingLimbs)
    {
        Target = target;
        Weapon = weapon;
    }
}
