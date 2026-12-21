using Content.Shared._Oxyd.Limbs;
using Robust.Shared.Map;
using Robust.Shared.Serialization;

namespace Content.Shared.Weapons.Melee.Events;

/// <summary>
/// Raised on the client when it attempts a heavy attack.
/// </summary>
[Serializable, NetSerializable]
public sealed class HeavyAttackEvent : AttackEvent
{
    public readonly NetEntity Weapon;

    /// <summary>
    /// As what the client swung at will not match server we'll have them tell us what they hit so we can verify.
    /// </summary>
    public HashSet<NetEntity> Entities;

    public HeavyAttackEvent(NetEntity weapon, HashSet<NetEntity> entities, NetCoordinates coordinates, OxydLimb targetLimbs = OxydLimb.Chest)
        : base(coordinates, targetLimbs)
    {
        Weapon = weapon;
        Entities = entities;
    }
}
