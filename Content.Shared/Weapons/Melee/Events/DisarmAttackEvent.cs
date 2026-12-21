using Content.Shared._Oxyd.Limbs;
using Robust.Shared.Map;
using Robust.Shared.Serialization;

namespace Content.Shared.Weapons.Melee.Events;

[Serializable, NetSerializable]
public sealed class DisarmAttackEvent : AttackEvent
{
    public NetEntity? Target;

    public DisarmAttackEvent(NetEntity? target, NetCoordinates coordinates, OxydLimb targetLimbs = OxydLimb.Chest)
        : base(coordinates, targetLimbs)
    {
        Target = target;
    }
}
