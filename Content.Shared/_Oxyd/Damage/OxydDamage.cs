using Robust.Shared.Prototypes;
using Robust.Shared.Serialization;

namespace Content.Shared._Oxyd.Damage;

/// <summary>
/// Individual (Amount, ArmorPen) hit entry inside an <see cref="OxydDamage"/> bucket.
/// </summary>
[DataDefinition, Serializable, NetSerializable]
public partial record struct OxydDamageEntry
{
    [DataField]
    public float Amount;

    [DataField]
    public float ArmorPen;

    public OxydDamageEntry(float amount, float armorPen = 0f)
    {
        Amount = amount;
        ArmorPen = armorPen;
    }
}

/// <summary>
/// A single-type damage bucket storing an array of individual (Amount, ArmorPen) hit entries.
/// Canonical arrays are sorted ascending by <c>(uint)Type</c>.
/// </summary>
[DataDefinition, Serializable, NetSerializable]
public partial struct OxydDamage
{
    [DataField(required: true)]
    public OxydDamageType Type;

    [DataField(required: true)]
    public OxydDamageEntry[] Entries;

    public OxydDamage(OxydDamageType type, OxydDamageEntry[] entries)
    {
        Type = type;
        Entries = entries;
    }

    public readonly OxydDamage Clone()
    {
        if (Entries is null || Entries.Length == 0)
            return new OxydDamage(Type, Array.Empty<OxydDamageEntry>());

        var copy = new OxydDamageEntry[Entries.Length];
        Array.Copy(Entries, copy, Entries.Length);
        return new OxydDamage(Type, copy);
    }
}

/// <summary>
/// Shared immutable damage prototype. Unmodified bullets/weapons reference this single instance
/// via <see cref="ProtoId{T}"/> without allocating per-entity arrays.
/// </summary>
[Prototype]
public sealed partial class OxydDamagePrototype : IPrototype
{
    [IdDataField]
    public string ID { get; private set; } = default!;

    [DataField("damages", required: true)]
    public OxydDamage[] Damages { get; private set; } = Array.Empty<OxydDamage>();
}

/// <summary>
/// Value-type copy-on-write damage reference stored on components.
/// </summary>
[DataDefinition, Serializable, NetSerializable]
public partial struct OxydDamageRef
{
    [DataField("proto")]
    public ProtoId<OxydDamagePrototype>? Proto;

    [DataField("inline")]
    public OxydDamage[]? Inline;

    /// <summary>Returns read-only view with ZERO allocation. Callers MUST NOT mutate returned arrays.</summary>
    public readonly ReadOnlyMemory<OxydDamage> ResolveReadOnly(IPrototypeManager protoMan)
    {
        if (Inline is not null)
            return Inline;

        if (Proto is { } protoId && protoMan.TryIndex(protoId, out var proto))
            return proto.Damages;

        return ReadOnlyMemory<OxydDamage>.Empty;
    }

    /// <summary>Always returns a brand-new deep copy safe for *InPlace mutation and pipeline calculation.</summary>
    public readonly OxydDamage[] ResolveCopy(IPrototypeManager protoMan)
        => OxydDamageHelpers.DeepClone(ResolveReadOnly(protoMan).Span);

    /// <summary>
    /// Copy-on-write override. Call ONLY when a runtime modifier actually changes damage.
    /// </summary>
    public void SetRuntimeOverride(OxydDamage[] ownedModifiedCopy)
    {
        Inline = ownedModifiedCopy;
    }

    public readonly bool IsEmpty(IPrototypeManager protoMan)
        => ResolveReadOnly(protoMan).IsEmpty;

    public readonly OxydDamageRef Clone()
        => new()
        {
            Proto = Proto,
            Inline = Inline is not null ? OxydDamageHelpers.DeepClone(Inline) : null,
        };
}
