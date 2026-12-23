namespace Content.Shared._Oxyd.Damage;

public static class OxydDamageHelpers
{
    // =========================================================================
    // A. PURE / NON-MUTATING HELPERS (Always allocate fresh copy; safe on prototypes!)
    // =========================================================================
    public static OxydDamage[] DeepClone(ReadOnlySpan<OxydDamage> source)
    {
        if (source.IsEmpty)
            return Array.Empty<OxydDamage>();

        var result = new OxydDamage[source.Length];
        for (var i = 0; i < source.Length; i++)
            result[i] = source[i].Clone();
        return result;
    }

    public static OxydDamage[] MultiplyAll(ReadOnlySpan<OxydDamage> source, float multiplier, bool scaleArmorPen = false, bool clampNonNegative = true)
    {
        var copy = DeepClone(source);
        MultiplyAllInPlace(copy, multiplier, scaleArmorPen, clampNonNegative);
        return copy;
    }

    public static OxydDamage[] DivideAll(ReadOnlySpan<OxydDamage> source, float divisor, bool scaleArmorPen = false, bool clampNonNegative = true)
    {
        if (MathF.Abs(divisor) < 1e-6f)
            throw new DivideByZeroException("Cannot divide OxydDamage by near-zero divisor.");
        return MultiplyAll(source, 1f / divisor, scaleArmorPen, clampNonNegative);
    }

    public static OxydDamage[] MultiplyMask(ReadOnlySpan<OxydDamage> source, OxydDamageType typeMask, float multiplier, bool scaleArmorPen = false, bool clampNonNegative = true)
    {
        var copy = DeepClone(source);
        MultiplyMaskInPlace(copy, typeMask, multiplier, scaleArmorPen, clampNonNegative);
        return copy;
    }

    public static OxydDamage[] MultiplyGroup(ReadOnlySpan<OxydDamage> source, OxydDamageGroup groupMask, float multiplier, bool scaleArmorPen = false, bool clampNonNegative = true)
        => MultiplyMask(source, groupMask.ToTypeMask(), multiplier, scaleArmorPen, clampNonNegative);

    public static OxydDamage[] MultiplyByTypeMap(ReadOnlySpan<OxydDamage> source, IReadOnlyDictionary<OxydDamageType, float> multipliers, bool scaleArmorPen = false, bool clampNonNegative = true)
    {
        var copy = DeepClone(source);
        MultiplyByTypeMapInPlace(copy, multipliers, scaleArmorPen, clampNonNegative);
        return copy;
    }

    public static OxydDamage[] CombineByType(ReadOnlySpan<OxydDamage> source)
        => CombineByType(source, ReadOnlySpan<OxydDamage>.Empty);

    public static OxydDamage[] CombineByType(ReadOnlySpan<OxydDamage> first, ReadOnlySpan<OxydDamage> second)
    {
        var presentMask = OxydDamageType.None;

        for (var i = 0; i < first.Length; i++)
        {
            var d = first[i];
            if (d.Type.IsSingleType() && d.Entries is { Length: > 0 })
                presentMask |= d.Type;
        }

        for (var i = 0; i < second.Length; i++)
        {
            var d = second[i];
            if (d.Type.IsSingleType() && d.Entries is { Length: > 0 })
                presentMask |= d.Type;
        }

        if (presentMask == OxydDamageType.None)
            return Array.Empty<OxydDamage>();

        var result = new OxydDamage[presentMask.CountTypes()];
        var outIdx = 0;

        foreach (var type in presentMask.EnumerateTypes())
        {
            var totalEntries = 0;
            for (var i = 0; i < first.Length; i++)
            {
                if (first[i].Type == type && first[i].Entries is { Length: > 0 } e1)
                    totalEntries += e1.Length;
            }

            for (var i = 0; i < second.Length; i++)
            {
                if (second[i].Type == type && second[i].Entries is { Length: > 0 } e2)
                    totalEntries += e2.Length;
            }

            var merged = new OxydDamageEntry[totalEntries];
            var cursor = 0;

            for (var i = 0; i < first.Length; i++)
            {
                if (first[i].Type == type && first[i].Entries is { Length: > 0 } e1)
                {
                    Array.Copy(e1, 0, merged, cursor, e1.Length);
                    cursor += e1.Length;
                }
            }

            for (var i = 0; i < second.Length; i++)
            {
                if (second[i].Type == type && second[i].Entries is { Length: > 0 } e2)
                {
                    Array.Copy(e2, 0, merged, cursor, e2.Length);
                    cursor += e2.Length;
                }
            }

            result[outIdx++] = new OxydDamage(type, merged);
        }

        return result;
    }

    public static OxydDamage[] CombineByType(params OxydDamage[][] groups)
    {
        if (groups.Length == 0)
            return Array.Empty<OxydDamage>();
        if (groups.Length == 1)
            return CombineByType((ReadOnlySpan<OxydDamage>)groups[0]);
        if (groups.Length == 2)
            return CombineByType((ReadOnlySpan<OxydDamage>)groups[0], (ReadOnlySpan<OxydDamage>)groups[1]);

        var presentMask = OxydDamageType.None;
        for (var g = 0; g < groups.Length; g++)
        {
            var grp = groups[g];
            if (grp is null)
                continue;
            for (var i = 0; i < grp.Length; i++)
            {
                var d = grp[i];
                if (d.Type.IsSingleType() && d.Entries is { Length: > 0 })
                    presentMask |= d.Type;
            }
        }

        if (presentMask == OxydDamageType.None)
            return Array.Empty<OxydDamage>();

        var result = new OxydDamage[presentMask.CountTypes()];
        var outIdx = 0;

        foreach (var type in presentMask.EnumerateTypes())
        {
            var totalEntries = 0;
            for (var g = 0; g < groups.Length; g++)
            {
                var grp = groups[g];
                if (grp is null)
                    continue;
                for (var i = 0; i < grp.Length; i++)
                {
                    if (grp[i].Type == type && grp[i].Entries is { Length: > 0 } e)
                        totalEntries += e.Length;
                }
            }

            var merged = new OxydDamageEntry[totalEntries];
            var cursor = 0;
            for (var g = 0; g < groups.Length; g++)
            {
                var grp = groups[g];
                if (grp is null)
                    continue;
                for (var i = 0; i < grp.Length; i++)
                {
                    if (grp[i].Type == type && grp[i].Entries is { Length: > 0 } e)
                    {
                        Array.Copy(e, 0, merged, cursor, e.Length);
                        cursor += e.Length;
                    }
                }
            }

            result[outIdx++] = new OxydDamage(type, merged);
        }

        return result;
    }

    public static OxydDamageType GetTypeMask(ReadOnlySpan<OxydDamage> source)
    {
        var mask = OxydDamageType.None;
        for (var i = 0; i < source.Length; i++)
        {
            if (source[i].Entries is { Length: > 0 })
                mask |= source[i].Type;
        }
        return mask;
    }

    public static bool IsAllZero(ReadOnlySpan<OxydDamage> source)
    {
        for (var i = 0; i < source.Length; i++)
        {
            var entries = source[i].Entries;
            if (entries is null)
                continue;
            for (var j = 0; j < entries.Length; j++)
            {
                if (entries[j].Amount > 0f)
                    return false;
            }
        }
        return true;
    }

    public static float SumOfMask(ReadOnlySpan<OxydDamage> source, OxydDamageType typeMask)
    {
        var total = 0f;
        for (var i = 0; i < source.Length; i++)
        {
            if (!source[i].Type.HasAny(typeMask))
                continue;
            var entries = source[i].Entries;
            if (entries is null)
                continue;
            for (var j = 0; j < entries.Length; j++)
                total += entries[j].Amount;
        }
        return total;
    }

    public static float SumOfGroup(ReadOnlySpan<OxydDamage> source, OxydDamageGroup groupMask)
        => SumOfMask(source, groupMask.ToTypeMask());

    public static float SumAll(ReadOnlySpan<OxydDamage> source)
        => SumOfMask(source, OxydDamageType.All);

    public static void SumPerType(ReadOnlySpan<OxydDamage> source, Span<float> destination)
    {
        destination.Clear();
        for (var i = 0; i < source.Length; i++)
        {
            var d = source[i];
            if (!d.Type.IsSingleType() || d.Entries is null)
                continue;
            var idx = d.Type.ToBitIndex();
            var entries = d.Entries;
            for (var j = 0; j < entries.Length; j++)
                destination[idx] += entries[j].Amount;
        }
    }

    public static float[] SumPerType(ReadOnlySpan<OxydDamage> source)
    {
        var sums = new float[OxydDamageTypeExtensions.DamageTypeCount];
        SumPerType(source, sums);
        return sums;
    }

    public static OxydDamage[] AddToEach(ReadOnlySpan<OxydDamage> source, float delta, bool clampNonNegative = true)
    {
        var copy = DeepClone(source);
        AddToEachInPlace(copy, delta, clampNonNegative);
        return copy;
    }

    public static OxydDamage[] SubtractFromEach(ReadOnlySpan<OxydDamage> source, float amount, bool clampNonNegative = true)
        => AddToEach(source, -amount, clampNonNegative);

    public static OxydDamage[] AddToMask(ReadOnlySpan<OxydDamage> source, OxydDamageType typeMask, float delta, bool clampNonNegative = true)
    {
        var copy = DeepClone(source);
        AddToMaskInPlace(copy, typeMask, delta, clampNonNegative);
        return copy;
    }

    public static OxydDamage[] SubtractFromMask(ReadOnlySpan<OxydDamage> source, OxydDamageType typeMask, float amount, bool clampNonNegative = true)
        => AddToMask(source, typeMask, -amount, clampNonNegative);

    public static OxydDamage[] AddArmorPenToEach(ReadOnlySpan<OxydDamage> source, float penDelta, OxydDamageType typeMask = OxydDamageType.All, bool clampNonNegative = true)
    {
        var copy = DeepClone(source);
        AddArmorPenInPlace(copy, penDelta, typeMask, clampNonNegative);
        return copy;
    }

    public static OxydDamage[] PruneZero(ReadOnlySpan<OxydDamage> source)
    {
        var copy = DeepClone(source);
        PruneZeroInPlace(ref copy);
        return copy;
    }

    // =========================================================================
    // B. MUTATING (*InPlace) HELPERS — ZERO-COPY FOR OWNED COPIES ONLY!
    // =========================================================================
    public static void MultiplyAllInPlace(Span<OxydDamage> ownedCopy, float multiplier, bool scaleArmorPen = false, bool clampNonNegative = true)
        => MultiplyMaskInPlace(ownedCopy, OxydDamageType.All, multiplier, scaleArmorPen, clampNonNegative);

    public static void DivideAllInPlace(Span<OxydDamage> ownedCopy, float divisor, bool scaleArmorPen = false, bool clampNonNegative = true)
    {
        if (MathF.Abs(divisor) < 1e-6f)
            throw new DivideByZeroException("Cannot divide OxydDamage by near-zero divisor.");
        MultiplyAllInPlace(ownedCopy, 1f / divisor, scaleArmorPen, clampNonNegative);
    }

    public static void MultiplyMaskInPlace(Span<OxydDamage> ownedCopy, OxydDamageType typeMask, float multiplier, bool scaleArmorPen = false, bool clampNonNegative = true)
    {
        for (var i = 0; i < ownedCopy.Length; i++)
        {
            if (!ownedCopy[i].Type.HasAny(typeMask))
                continue;
            var entries = ownedCopy[i].Entries;
            if (entries is null)
                continue;

            for (var j = 0; j < entries.Length; j++)
            {
                ref var e = ref entries[j];
                e.Amount *= multiplier;
                if (clampNonNegative && e.Amount < 0f)
                    e.Amount = 0f;
                if (scaleArmorPen)
                {
                    e.ArmorPen *= multiplier;
                    if (clampNonNegative && e.ArmorPen < 0f)
                        e.ArmorPen = 0f;
                }
            }
        }
    }

    public static void MultiplyGroupInPlace(Span<OxydDamage> ownedCopy, OxydDamageGroup groupMask, float multiplier, bool scaleArmorPen = false, bool clampNonNegative = true)
        => MultiplyMaskInPlace(ownedCopy, groupMask.ToTypeMask(), multiplier, scaleArmorPen, clampNonNegative);

    public static void MultiplyByTypeMapInPlace(Span<OxydDamage> ownedCopy, IReadOnlyDictionary<OxydDamageType, float> multipliers, bool scaleArmorPen = false, bool clampNonNegative = true)
    {
        for (var i = 0; i < ownedCopy.Length; i++)
        {
            if (!multipliers.TryGetValue(ownedCopy[i].Type, out var mult))
                continue;
            var entries = ownedCopy[i].Entries;
            if (entries is null)
                continue;

            for (var j = 0; j < entries.Length; j++)
            {
                ref var e = ref entries[j];
                e.Amount *= mult;
                if (clampNonNegative && e.Amount < 0f)
                    e.Amount = 0f;
                if (scaleArmorPen)
                {
                    e.ArmorPen *= mult;
                    if (clampNonNegative && e.ArmorPen < 0f)
                        e.ArmorPen = 0f;
                }
            }
        }
    }

    public static void AddToEachInPlace(Span<OxydDamage> ownedCopy, float delta, bool clampNonNegative = true)
        => AddToMaskInPlace(ownedCopy, OxydDamageType.All, delta, clampNonNegative);

    public static void SubtractFromEachInPlace(Span<OxydDamage> ownedCopy, float amount, bool clampNonNegative = true)
        => AddToEachInPlace(ownedCopy, -amount, clampNonNegative);

    public static void AddToMaskInPlace(Span<OxydDamage> ownedCopy, OxydDamageType typeMask, float delta, bool clampNonNegative = true)
    {
        for (var i = 0; i < ownedCopy.Length; i++)
        {
            if (!ownedCopy[i].Type.HasAny(typeMask))
                continue;
            var entries = ownedCopy[i].Entries;
            if (entries is null)
                continue;

            for (var j = 0; j < entries.Length; j++)
            {
                ref var e = ref entries[j];
                e.Amount += delta;
                if (clampNonNegative && e.Amount < 0f)
                    e.Amount = 0f;
            }
        }
    }

    public static void SubtractFromMaskInPlace(Span<OxydDamage> ownedCopy, OxydDamageType typeMask, float amount, bool clampNonNegative = true)
        => AddToMaskInPlace(ownedCopy, typeMask, -amount, clampNonNegative);

    public static void AddArmorPenInPlace(Span<OxydDamage> ownedCopy, float penDelta, OxydDamageType typeMask = OxydDamageType.All, bool clampNonNegative = true)
    {
        for (var i = 0; i < ownedCopy.Length; i++)
        {
            if (!ownedCopy[i].Type.HasAny(typeMask))
                continue;
            var entries = ownedCopy[i].Entries;
            if (entries is null)
                continue;

            for (var j = 0; j < entries.Length; j++)
            {
                ref var e = ref entries[j];
                e.ArmorPen += penDelta;
                if (clampNonNegative && e.ArmorPen < 0f)
                    e.ArmorPen = 0f;
            }
        }
    }

    public static void CombineByTypeInPlace(ref OxydDamage[] ownedCopy, ReadOnlySpan<OxydDamage> additional)
    {
        if (additional.IsEmpty)
            return;

        ownedCopy = CombineByType(ownedCopy, additional);
    }

    public static void FilterMaskInPlace(ref OxydDamage[] ownedCopy, OxydDamageType allowedMask)
    {
        var keepCount = 0;
        for (var i = 0; i < ownedCopy.Length; i++)
        {
            if (ownedCopy[i].Type.HasAny(allowedMask))
                keepCount++;
        }

        if (keepCount == ownedCopy.Length)
            return;

        if (keepCount == 0)
        {
            ownedCopy = Array.Empty<OxydDamage>();
            return;
        }

        var next = new OxydDamage[keepCount];
        var outIdx = 0;
        for (var i = 0; i < ownedCopy.Length; i++)
        {
            if (ownedCopy[i].Type.HasAny(allowedMask))
                next[outIdx++] = ownedCopy[i];
        }

        ownedCopy = next;
    }

    public static void PruneZeroInPlace(ref OxydDamage[] ownedCopy)
    {
        var nonEmptyBuckets = 0;
        var needsCompact = false;
        for (var i = 0; i < ownedCopy.Length; i++)
        {
            var entries = ownedCopy[i].Entries;
            if (entries is null || entries.Length == 0)
            {
                needsCompact = true;
                continue;
            }

            var alive = 0;
            for (var j = 0; j < entries.Length; j++)
            {
                if (entries[j].Amount > 0f)
                    alive++;
            }

            if (alive != entries.Length)
                needsCompact = true;
            if (alive > 0)
                nonEmptyBuckets++;
        }

        if (!needsCompact)
            return;

        if (nonEmptyBuckets == 0)
        {
            ownedCopy = Array.Empty<OxydDamage>();
            return;
        }

        var next = new OxydDamage[nonEmptyBuckets];
        var outIdx = 0;
        for (var i = 0; i < ownedCopy.Length; i++)
        {
            var entries = ownedCopy[i].Entries;
            if (entries is null || entries.Length == 0)
                continue;

            var alive = 0;
            for (var j = 0; j < entries.Length; j++)
            {
                if (entries[j].Amount > 0f)
                    alive++;
            }

            if (alive == 0)
                continue;

            if (alive == entries.Length)
            {
                next[outIdx++] = ownedCopy[i];
                continue;
            }

            var filtered = new OxydDamageEntry[alive];
            var fIdx = 0;
            for (var j = 0; j < entries.Length; j++)
            {
                if (entries[j].Amount > 0f)
                    filtered[fIdx++] = entries[j];
            }

            next[outIdx++] = new OxydDamage(ownedCopy[i].Type, filtered);
        }

        ownedCopy = next;
    }

    public static void SortByTypeInPlace(Span<OxydDamage> ownedCopy)
    {
        for (var i = 1; i < ownedCopy.Length; i++)
        {
            var key = ownedCopy[i];
            var j = i - 1;
            while (j >= 0 && (uint)ownedCopy[j].Type > (uint)key.Type)
            {
                ownedCopy[j + 1] = ownedCopy[j];
                j--;
            }

            ownedCopy[j + 1] = key;
        }
    }
}
