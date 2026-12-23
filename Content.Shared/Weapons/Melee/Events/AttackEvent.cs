using Content.Shared._Oxyd.Limbs;
using Content.Shared.Damage;
using Robust.Shared.Map;
using Robust.Shared.Serialization;

namespace Content.Shared.Weapons.Melee.Events
{
    [Serializable, NetSerializable]
    public abstract class AttackEvent : EntityEventArgs
    {
        /// <summary>
        /// Coordinates being attacked.
        /// </summary>
        public readonly NetCoordinates Coordinates;
        public readonly OxydLimb TargetLimbs;
        public readonly OxydLimb UsingLimbs;

        protected AttackEvent(NetCoordinates coordinates, OxydLimb targetLimbs = OxydLimb.Chest, OxydLimb usingLimbs = OxydLimb.Arms)
        {
            Coordinates = coordinates;
            TargetLimbs = targetLimbs;
            UsingLimbs = usingLimbs;
        }
    }

    /// <summary>
    ///     Event raised on entities that have been attacked.
    /// </summary>
    public sealed class AttackedEvent : EntityEventArgs
    {
        /// <summary>
        ///     Entity used to attack, for broadcast purposes.
        /// </summary>
        public EntityUid Used { get; }

        /// <summary>
        ///     Entity that triggered the attack.
        /// </summary>
        public EntityUid User { get; }

        /// <summary>
        ///     The original location that was clicked by the user.
        /// </summary>
        public EntityCoordinates ClickLocation { get; }

        public DamageSpecifier BonusDamage = new();
        public OxydLimb TargetLimbs { get; }
        public OxydLimb UsingLimbs { get; }

        public AttackedEvent(EntityUid used, EntityUid user, EntityCoordinates clickLocation, OxydLimb targetLimbs = OxydLimb.Chest, OxydLimb usingLimbs = OxydLimb.Arms)
        {
            Used = used;
            User = user;
            ClickLocation = clickLocation;
            TargetLimbs = targetLimbs;
            UsingLimbs = usingLimbs;
        }
    }
}
