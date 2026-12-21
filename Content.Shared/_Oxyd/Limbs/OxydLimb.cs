using System.Numerics;
using Robust.Shared.Random;
using Robust.Shared.Serialization;
using Robust.Shared.Utility;

namespace Content.Shared._Oxyd.Limbs;

/// <summary>
/// Flags enum representing targetable body limbs.
/// Uses <see cref="ushort"/> because 9 limbs (bits 0..8) exceed byte capacity.
/// </summary>
[Flags, Serializable, NetSerializable]
public enum OxydLimb : ushort
{
    None     = 0,
    Head     = 1 << 0,
    Eyes     = 1 << 1,
    Mouth    = 1 << 2,
    Chest    = 1 << 3,
    LeftArm  = 1 << 4,
    RightArm = 1 << 5,
    Groin    = 1 << 6,
    LeftLeg  = 1 << 7,
    RightLeg = 1 << 8,

    AllHead  = Head | Eyes | Mouth,
    Arms     = LeftArm | RightArm,
    Legs     = LeftLeg | RightLeg,
    Torso    = Chest | Groin,
    All      = Head | Eyes | Mouth | Chest | LeftArm | RightArm | Groin | LeftLeg | RightLeg,
}

public static class OxydLimbExtensions
{
    public const int LimbCount = 9;

    public static readonly OxydLimb[] AllSingleLimbs =
    [
        OxydLimb.Head,
        OxydLimb.Eyes,
        OxydLimb.Mouth,
        OxydLimb.Chest,
        OxydLimb.LeftArm,
        OxydLimb.RightArm,
        OxydLimb.Groin,
        OxydLimb.LeftLeg,
        OxydLimb.RightLeg,
    ];

    public static int CountLimbs(this OxydLimb flags)
        => BitOperations.PopCount((uint)(flags & OxydLimb.All));

    public static bool IsSingleLimb(this OxydLimb flags)
        => flags.CountLimbs() == 1;

    public static bool HasAny(this OxydLimb flags, OxydLimb mask)
        => (flags & mask) != OxydLimb.None;

    public static bool HasAll(this OxydLimb flags, OxydLimb mask)
        => (flags & mask) == mask;

    public static OxydLimb Sanitize(this OxydLimb flags, OxydLimb fallback = OxydLimb.Chest)
    {
        var valid = flags & OxydLimb.All;
        return valid == OxydLimb.None ? fallback : valid;
    }

    public static int ToBitIndex(this OxydLimb singleLimb)
    {
        DebugTools.Assert(singleLimb.IsSingleLimb(), $"Expected single limb flag, got {singleLimb}.");
        return BitOperations.TrailingZeroCount((uint)(singleLimb & OxydLimb.All));
    }

    public static OxydLimb PickRandom(this OxydLimb flags, IRobustRandom random)
    {
        var rem = (uint)(flags & OxydLimb.All);
        var count = BitOperations.PopCount(rem);
        if (count == 0)
            return OxydLimb.Chest;

        var pick = random.Next(count);
        for (var i = 0; i < pick; i++)
            rem &= rem - 1;

        var lsb = rem & (0u - rem);
        return (OxydLimb)lsb;
    }

    public static OxydLimbEnumerator EnumerateLimbs(this OxydLimb flags)
        => new(flags & OxydLimb.All);

    public struct OxydLimbEnumerator
    {
        private uint _remaining;

        public OxydLimbEnumerator(OxydLimb mask)
        {
            _remaining = (uint)(mask & OxydLimb.All);
            Current = OxydLimb.None;
        }

        public OxydLimb Current { get; private set; }

        public OxydLimbEnumerator GetEnumerator() => this;

        public bool MoveNext()
        {
            if (_remaining == 0)
                return false;

            var lsb = _remaining & (0u - _remaining);
            _remaining ^= lsb;
            Current = (OxydLimb)lsb;
            return true;
        }
    }
}
