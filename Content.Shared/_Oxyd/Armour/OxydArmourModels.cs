using Content.Shared._Oxyd.Damage;
using Content.Shared._Oxyd.Limbs;
using Robust.Shared.Audio;
using Robust.Shared.Serialization;

namespace Content.Shared._Oxyd.Armour;

[Serializable, NetSerializable]
public enum OxydArmourDegradationModel : byte
{
    Kevlar = 0,
    Metallic = 1,
    Ceramic = 2,
}

[DataDefinition, Serializable, NetSerializable]
public partial record struct OxydCeramicThreshold : IEquatable<OxydCeramicThreshold>
{
    [DataField(required: true)]
    public float MinDamage;

    [DataField]
    public float? MaxDamage;

    [DataField(required: true)]
    public float Degradation;

    [DataField]
    public SoundSpecifier? Sound;

    public readonly bool Equals(OxydCeramicThreshold other)
    {
        if (MathF.Abs(MinDamage - other.MinDamage) > 1e-5f ||
            MathF.Abs(Degradation - other.Degradation) > 1e-5f)
            return false;

        if (MaxDamage.HasValue != other.MaxDamage.HasValue)
            return false;

        if (MaxDamage.HasValue && MathF.Abs(MaxDamage.Value - other.MaxDamage!.Value) > 1e-5f)
            return false;

        return OxydArmourModelConfig.SoundSpecifierEquals(Sound, other.Sound);
    }

    public override readonly int GetHashCode()
        => HashCode.Combine(
            MathF.Round(MinDamage, 3),
            MaxDamage.HasValue ? MathF.Round(MaxDamage.Value, 3) : -1f,
            MathF.Round(Degradation, 3),
            OxydArmourModelConfig.SoundSpecifierHash(Sound));
}

[DataDefinition, Serializable, NetSerializable]
public sealed partial class OxydArmourModelConfig : IEquatable<OxydArmourModelConfig>
{
    [DataField]
    public SoundSpecifier? BlockSound;

    [DataField]
    public float KevlarMultiplier = 1.0f;

    [DataField]
    public float MetallicNonPierceMultiplier = 0.1f;

    [DataField]
    public float MetallicPierceMultiplier = 3.0f;

    [DataField]
    public OxydCeramicThreshold[]? CeramicThresholds;

    public OxydArmourModelConfig Clone()
    {
        OxydCeramicThreshold[]? copy = null;
        if (CeramicThresholds is not null)
        {
            copy = new OxydCeramicThreshold[CeramicThresholds.Length];
            Array.Copy(CeramicThresholds, copy, CeramicThresholds.Length);
        }

        return new OxydArmourModelConfig
        {
            BlockSound = BlockSound,
            KevlarMultiplier = KevlarMultiplier,
            MetallicNonPierceMultiplier = MetallicNonPierceMultiplier,
            MetallicPierceMultiplier = MetallicPierceMultiplier,
            CeramicThresholds = copy,
        };
    }

    public bool Equals(OxydArmourModelConfig? other)
    {
        if (other is null)
            return false;
        if (ReferenceEquals(this, other))
            return true;

        if (!SoundSpecifierEquals(BlockSound, other.BlockSound) ||
            MathF.Abs(KevlarMultiplier - other.KevlarMultiplier) > 1e-5f ||
            MathF.Abs(MetallicNonPierceMultiplier - other.MetallicNonPierceMultiplier) > 1e-5f ||
            MathF.Abs(MetallicPierceMultiplier - other.MetallicPierceMultiplier) > 1e-5f)
            return false;

        if (CeramicThresholds is null && other.CeramicThresholds is null)
            return true;
        if (CeramicThresholds is null || other.CeramicThresholds is null)
            return false;
        if (CeramicThresholds.Length != other.CeramicThresholds.Length)
            return false;

        for (var i = 0; i < CeramicThresholds.Length; i++)
        {
            if (!CeramicThresholds[i].Equals(other.CeramicThresholds[i]))
                return false;
        }

        return true;
    }

    public override bool Equals(object? obj) => obj is OxydArmourModelConfig other && Equals(other);

    public override int GetHashCode()
        => HashCode.Combine(
            SoundSpecifierHash(BlockSound),
            MathF.Round(KevlarMultiplier, 3),
            MathF.Round(MetallicNonPierceMultiplier, 3),
            MathF.Round(MetallicPierceMultiplier, 3),
            CeramicThresholds?.Length ?? 0);

    public static bool SoundSpecifierEquals(SoundSpecifier? a, SoundSpecifier? b)
    {
        if (ReferenceEquals(a, b))
            return true;
        if (a is null || b is null)
            return false;

        if (!a.Params.Equals(b.Params))
            return false;

        if (a is SoundPathSpecifier pa && b is SoundPathSpecifier pb)
            return pa.Path == pb.Path;

        if (a is SoundCollectionSpecifier ca && b is SoundCollectionSpecifier cb)
            return ca.Collection == cb.Collection;

        return false;
    }

    public static int SoundSpecifierHash(SoundSpecifier? s)
    {
        if (s is null)
            return 0;

        return s switch
        {
            SoundPathSpecifier p => HashCode.Combine(1, p.Path, p.Params),
            SoundCollectionSpecifier c => HashCode.Combine(2, c.Collection, c.Params),
            _ => s.GetHashCode(),
        };
    }
}

[DataDefinition]
public sealed partial class OxydArmourLayerDefinition
{
    [DataField(required: true)]
    public OxydArmourDegradationModel DegradationModel = OxydArmourDegradationModel.Kevlar;

    [DataField(required: true)]
    public OxydLimb CoveredLimbs = OxydLimb.None;

    [DataField(required: true)]
    public Dictionary<OxydDamageType, float> FlatBlocks = new();

    [DataField]
    public OxydArmourModelConfig? ModelConfig;
}
