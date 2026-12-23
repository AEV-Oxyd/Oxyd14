using Content.Shared.Damage;
using Content.Shared.Damage.Prototypes;
using Content.Shared.FixedPoint;
using Robust.Shared.Prototypes;

namespace Content.Shared._Oxyd.Damage;

/// <summary>
/// Sandbox-safe 1-to-1 mapping helpers between base SS14 <see cref="DamageSpecifier"/> /
/// <see cref="DamageTypePrototype"/> / <see cref="DamageGroupPrototype"/> and Oxyd damage types.
/// </summary>
public static class OxydDamageMapping
{
    public static bool TryToOxydType(ProtoId<DamageTypePrototype> protoId, out OxydDamageType type)
    {
        type = protoId.Id switch
        {
            "Blunt" => OxydDamageType.Blunt,
            "Slash" => OxydDamageType.Slash,
            "Piercing" => OxydDamageType.Piercing,
            "Heat" => OxydDamageType.Heat,
            "Shock" => OxydDamageType.Shock,
            "Cold" => OxydDamageType.Cold,
            "Caustic" => OxydDamageType.Caustic,
            "Asphyxiation" => OxydDamageType.Asphyxiation,
            "Bloodloss" => OxydDamageType.Bloodloss,
            "Poison" => OxydDamageType.Poison,
            "Radiation" => OxydDamageType.Radiation,
            "Cellular" => OxydDamageType.Cellular,
            "Structural" => OxydDamageType.Structural,
            "Holy" => OxydDamageType.Holy,
            _ => OxydDamageType.None,
        };
        return type != OxydDamageType.None;
    }

    public static bool TryToProtoId(OxydDamageType singleType, out ProtoId<DamageTypePrototype> protoId)
    {
        switch (singleType)
        {
            case OxydDamageType.Blunt:
                protoId = "Blunt";
                return true;
            case OxydDamageType.Slash:
                protoId = "Slash";
                return true;
            case OxydDamageType.Piercing:
                protoId = "Piercing";
                return true;
            case OxydDamageType.Heat:
                protoId = "Heat";
                return true;
            case OxydDamageType.Shock:
                protoId = "Shock";
                return true;
            case OxydDamageType.Cold:
                protoId = "Cold";
                return true;
            case OxydDamageType.Caustic:
                protoId = "Caustic";
                return true;
            case OxydDamageType.Asphyxiation:
                protoId = "Asphyxiation";
                return true;
            case OxydDamageType.Bloodloss:
                protoId = "Bloodloss";
                return true;
            case OxydDamageType.Poison:
                protoId = "Poison";
                return true;
            case OxydDamageType.Radiation:
                protoId = "Radiation";
                return true;
            case OxydDamageType.Cellular:
                protoId = "Cellular";
                return true;
            case OxydDamageType.Structural:
                protoId = "Structural";
                return true;
            case OxydDamageType.Holy:
                protoId = "Holy";
                return true;
            default:
                protoId = default;
                return false;
        }
    }

    public static bool TryToOxydGroup(ProtoId<DamageGroupPrototype> groupId, out OxydDamageGroup group)
    {
        group = groupId.Id switch
        {
            "Brute" => OxydDamageGroup.Brute,
            "Burn" => OxydDamageGroup.Burn,
            "Airloss" => OxydDamageGroup.Airloss,
            "Toxin" => OxydDamageGroup.Toxin,
            "Genetic" => OxydDamageGroup.Genetic,
            "Structural" => OxydDamageGroup.Structural,
            "Metaphysical" => OxydDamageGroup.Metaphysical,
            _ => OxydDamageGroup.None,
        };
        return group != OxydDamageGroup.None;
    }

    public static bool HasUnmappedDamageTypes(DamageSpecifier spec)
    {
        foreach (var typeId in spec.DamageDict.Keys)
        {
            if (!TryToOxydType(typeId, out _))
                return true;
        }

        return false;
    }

    public static bool HasUnmappedDamageTypes(DamageContainerPrototype container, IPrototypeManager protoMan)
    {
        foreach (var typeId in container.SupportedTypes)
        {
            if (!TryToOxydType(typeId, out _))
                return true;
        }

        foreach (var groupId in container.SupportedGroups)
        {
            if (TryToOxydGroup(groupId, out _))
                continue;

            if (!protoMan.TryIndex(groupId, out var groupProto))
                return true;

            foreach (var typeId in groupProto.DamageTypes)
            {
                if (!TryToOxydType(typeId, out _))
                    return true;
            }
        }

        return false;
    }

    public static OxydDamageType FromDamageContainer(DamageContainerPrototype container, IPrototypeManager protoMan)
    {
        var mask = OxydDamageType.None;

        foreach (var typeId in container.SupportedTypes)
        {
            if (TryToOxydType(typeId, out var oxydType))
                mask |= oxydType;
        }

        foreach (var groupId in container.SupportedGroups)
        {
            if (TryToOxydGroup(groupId, out var oxydGroup))
            {
                mask |= oxydGroup.ToTypeMask();
            }
            else if (protoMan.TryIndex(groupId, out var groupProto))
            {
                foreach (var typeId in groupProto.DamageTypes)
                {
                    if (TryToOxydType(typeId, out var oxydType))
                        mask |= oxydType;
                }
            }
        }

        return mask;
    }

    /// <summary>
    /// Splits a <see cref="DamageSpecifier"/> into positive damage buckets (for <see cref="OxydDamageSystem.ApplyDamage"/>)
    /// and positive-magnitude healing amounts per type (from negative entries).
    /// </summary>
    public static void SplitDamageSpecifier(
        DamageSpecifier spec,
        out OxydDamage[] positiveDamages,
        out Dictionary<OxydDamageType, float>? healAmounts)
    {
        List<OxydDamage>? posList = null;
        healAmounts = null;

        foreach (var (typeId, value) in spec.DamageDict)
        {
            if (value == FixedPoint2.Zero)
                continue;

            if (!TryToOxydType(typeId, out var oxydType))
                continue;

            var amount = value.Float();
            if (amount > 0f)
            {
                posList ??= new List<OxydDamage>(spec.DamageDict.Count);
                posList.Add(new OxydDamage(oxydType, new[] { new OxydDamageEntry(amount, 0f) }));
            }
            else if (amount < 0f)
            {
                healAmounts ??= new Dictionary<OxydDamageType, float>();
                healAmounts[oxydType] = healAmounts.GetValueOrDefault(oxydType) + (-amount);
            }
        }

        positiveDamages = posList is { Count: > 0 } ? posList.ToArray() : Array.Empty<OxydDamage>();
    }

    public static Dictionary<OxydDamageType, float> ToTypeDictionary(DamageSpecifier spec)
    {
        var dict = new Dictionary<OxydDamageType, float>(spec.DamageDict.Count);
        foreach (var (typeId, value) in spec.DamageDict)
        {
            if (value <= FixedPoint2.Zero)
                continue;

            if (TryToOxydType(typeId, out var oxydType))
                dict[oxydType] = dict.GetValueOrDefault(oxydType) + value.Float();
        }

        return dict;
    }

    public static DamageSpecifier ToDamageSpecifier(ReadOnlySpan<OxydDamage> damages)
    {
        var spec = new DamageSpecifier();
        if (damages.IsEmpty)
            return spec;

        var sums = new float[OxydDamageTypeExtensions.DamageTypeCount];
        OxydDamageHelpers.SumPerType(damages, sums);

        for (var i = 0; i < sums.Length; i++)
        {
            if (sums[i] <= 0f)
                continue;

            var type = OxydDamageTypeExtensions.FromBitIndex(i);
            if (TryToProtoId(type, out var protoId))
                spec.DamageDict[protoId] = FixedPoint2.New(sums[i]);
        }

        return spec;
    }

    public static DamageSpecifier ToDamageSpecifier(OxydDamageableComponent comp)
    {
        var spec = new DamageSpecifier();
        if (comp.Limbs.Count == 0)
            return spec;

        var sums = new float[OxydDamageTypeExtensions.DamageTypeCount];
        foreach (var (_, state) in comp.Limbs)
        {
            foreach (var (type, amount) in state.Damage)
            {
                if (amount > 0f && type.IsSingleType())
                    sums[type.ToBitIndex()] += amount;
            }
        }

        for (var i = 0; i < sums.Length; i++)
        {
            if (sums[i] <= 0f)
                continue;

            var type = OxydDamageTypeExtensions.FromBitIndex(i);
            if (TryToProtoId(type, out var protoId))
                spec.DamageDict[protoId] = FixedPoint2.New(sums[i]);
        }

        return spec;
    }

    public static DamageSpecifier FromHealedDictionary(IReadOnlyDictionary<OxydDamageType, float>? healed)
    {
        var spec = new DamageSpecifier();
        if (healed is null || healed.Count == 0)
            return spec;

        foreach (var (type, amount) in healed)
        {
            if (amount <= 0f)
                continue;

            if (TryToProtoId(type, out var protoId))
                spec.DamageDict[protoId] = FixedPoint2.New(-amount);
        }

        return spec;
    }

    /// <summary>
    /// Applies a base SS14 <see cref="DamageModifierSet"/> (flat reduction first, then coefficient) in-place to an owned
    /// <see cref="OxydDamage"/> array, clamping negative results to 0.
    /// </summary>
    public static void ApplyModifierSetInPlace(Span<OxydDamage> ownedCopy, DamageModifierSet modifiers)
    {
        for (var i = 0; i < ownedCopy.Length; i++)
        {
            var bucket = ownedCopy[i];
            if (!bucket.Type.IsSingleType() || bucket.Entries is null || bucket.Entries.Length == 0)
                continue;

            if (!TryToProtoId(bucket.Type, out var protoId))
                continue;

            var hasFlat = modifiers.FlatReductions.TryGetValue(protoId, out var flat);
            var hasCoeff = modifiers.Coefficients.TryGetValue(protoId, out var coeff);
            if (!hasFlat && !hasCoeff)
                continue;

            var entries = bucket.Entries;
            for (var j = 0; j < entries.Length; j++)
            {
                ref var e = ref entries[j];
                if (e.Amount <= 0f)
                    continue;

                var val = e.Amount;
                if (hasFlat)
                    val = MathF.Max(0f, val - flat);
                if (hasCoeff)
                    val = MathF.Max(0f, val * coeff);

                e.Amount = val;
            }
        }
    }
}
