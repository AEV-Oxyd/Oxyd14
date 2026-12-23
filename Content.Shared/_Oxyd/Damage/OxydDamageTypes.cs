using System.Numerics;
using Robust.Shared.Serialization;

namespace Content.Shared._Oxyd.Damage;

[Flags, Serializable, NetSerializable]
public enum OxydDamageType : uint
{
    None         = 0,

    // Brute (bits 0..2)
    Blunt        = 1u << 0,
    Slash        = 1u << 1,
    Piercing     = 1u << 2,

    // Burn (bits 3..6)
    Heat         = 1u << 3,
    Shock        = 1u << 4,
    Cold         = 1u << 5,
    Caustic      = 1u << 6,

    // Airloss (bits 7..8)
    Asphyxiation = 1u << 7,
    Bloodloss    = 1u << 8,

    // Toxin (bits 9..10)
    Poison       = 1u << 9,
    Radiation    = 1u << 10,

    // Genetic (bit 11)
    Cellular     = 1u << 11,

    // Structural (bit 12)
    Structural   = 1u << 12,

    // Metaphysical (bit 13)
    Holy         = 1u << 13,

    BruteMask        = Blunt | Slash | Piercing,
    BurnMask         = Heat | Shock | Cold | Caustic,
    AirlossMask      = Asphyxiation | Bloodloss,
    ToxinMask        = Poison | Radiation,
    GeneticMask      = Cellular,
    StructuralMask   = Structural,
    MetaphysicalMask = Holy,
    All              = BruteMask | BurnMask | AirlossMask | ToxinMask | GeneticMask | StructuralMask | MetaphysicalMask,
}

[Flags, Serializable, NetSerializable]
public enum OxydDamageGroup : ushort
{
    None         = 0,
    Brute        = 1 << 0,
    Burn         = 1 << 1,
    Airloss      = 1 << 2,
    Toxin        = 1 << 3,
    Genetic      = 1 << 4,
    Structural   = 1 << 5,
    Metaphysical = 1 << 6,

    Physical     = Brute | Burn,
    All          = Brute | Burn | Airloss | Toxin | Genetic | Structural | Metaphysical,
}

public static class OxydDamageTypeExtensions
{
    public const int DamageTypeCount = 14;
    public const int DamageGroupCount = 7;

    public static bool IsSingleType(this OxydDamageType type)
        => BitOperations.IsPow2((uint)type) && (type & OxydDamageType.All) != OxydDamageType.None;

    public static int ToBitIndex(this OxydDamageType singleType)
        => BitOperations.TrailingZeroCount((uint)singleType);

    public static OxydDamageType FromBitIndex(int bitIndex)
        => (OxydDamageType)(1u << bitIndex);

    public static int CountTypes(this OxydDamageType mask)
        => BitOperations.PopCount((uint)(mask & OxydDamageType.All));

    public static bool HasAny(this OxydDamageType mask, OxydDamageType other)
        => (mask & other) != OxydDamageType.None;

    public static OxydDamageType ToTypeMask(this OxydDamageGroup groups)
    {
        var mask = OxydDamageType.None;
        if ((groups & OxydDamageGroup.Brute) != 0) mask |= OxydDamageType.BruteMask;
        if ((groups & OxydDamageGroup.Burn) != 0) mask |= OxydDamageType.BurnMask;
        if ((groups & OxydDamageGroup.Airloss) != 0) mask |= OxydDamageType.AirlossMask;
        if ((groups & OxydDamageGroup.Toxin) != 0) mask |= OxydDamageType.ToxinMask;
        if ((groups & OxydDamageGroup.Genetic) != 0) mask |= OxydDamageType.GeneticMask;
        if ((groups & OxydDamageGroup.Structural) != 0) mask |= OxydDamageType.StructuralMask;
        if ((groups & OxydDamageGroup.Metaphysical) != 0) mask |= OxydDamageType.MetaphysicalMask;
        return mask;
    }

    public static OxydDamageGroup ToGroupMask(this OxydDamageType types)
    {
        var mask = OxydDamageGroup.None;
        if ((types & OxydDamageType.BruteMask) != 0) mask |= OxydDamageGroup.Brute;
        if ((types & OxydDamageType.BurnMask) != 0) mask |= OxydDamageGroup.Burn;
        if ((types & OxydDamageType.AirlossMask) != 0) mask |= OxydDamageGroup.Airloss;
        if ((types & OxydDamageType.ToxinMask) != 0) mask |= OxydDamageGroup.Toxin;
        if ((types & OxydDamageType.GeneticMask) != 0) mask |= OxydDamageGroup.Genetic;
        if ((types & OxydDamageType.StructuralMask) != 0) mask |= OxydDamageGroup.Structural;
        if ((types & OxydDamageType.MetaphysicalMask) != 0) mask |= OxydDamageGroup.Metaphysical;
        return mask;
    }

    public static OxydDamageTypeEnumerator EnumerateTypes(this OxydDamageType mask)
        => new(mask & OxydDamageType.All);

    public struct OxydDamageTypeEnumerator
    {
        private uint _remaining;

        public OxydDamageTypeEnumerator(OxydDamageType mask)
        {
            _remaining = (uint)(mask & OxydDamageType.All);
            Current = OxydDamageType.None;
        }

        public OxydDamageType Current { get; private set; }

        public OxydDamageTypeEnumerator GetEnumerator() => this;

        public bool MoveNext()
        {
            if (_remaining == 0)
                return false;

            var lsb = _remaining & (0u - _remaining);
            _remaining ^= lsb;
            Current = (OxydDamageType)lsb;
            return true;
        }
    }
}
