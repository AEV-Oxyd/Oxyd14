using Content.Shared._Oxyd.Limbs;

namespace Content.Shared._Oxyd.Damage;

public enum OxydMultiLimbMode : byte
{
    SplitEqually = 0,
    SingleOnly = 1,
    FullToEach = 2,
}

public readonly record struct OxydDamageResult(
    bool Applied,
    float TotalApplied,
    OxydLimb AffectedLimbs,
    OxydDamage[] RemainingDamages)
{
    public static OxydDamageResult None => new(false, 0f, OxydLimb.None, Array.Empty<OxydDamage>());
}

[ByRefEvent]
public struct OxydBeforeDamageEvent
{
    public readonly EntityUid Target;
    public OxydLimb TargetLimbs;
    public readonly EntityUid? Origin;
    public readonly EntityUid? Source;
    public OxydDamage[] Damages;
    public bool IgnoreShields;
    public bool IgnoreArmor;
    public bool IgnoreModifiers;
    public bool SimulateOnly;
    public bool Cancelled;

    public OxydBeforeDamageEvent(
        EntityUid target,
        OxydLimb targetLimbs,
        EntityUid? origin,
        EntityUid? source,
        OxydDamage[] damages,
        bool ignoreShields = false,
        bool ignoreArmor = false,
        bool ignoreModifiers = false,
        bool simulateOnly = false)
    {
        Target = target;
        TargetLimbs = targetLimbs;
        Origin = origin;
        Source = source;
        Damages = damages;
        IgnoreShields = ignoreShields;
        IgnoreArmor = ignoreArmor;
        IgnoreModifiers = ignoreModifiers;
        SimulateOnly = simulateOnly;
    }
}

[ByRefEvent]
public struct OxydDamageAppliedEvent
{
    public readonly EntityUid Target;
    public readonly OxydLimb Limb;
    public readonly EntityUid? Origin;
    public readonly EntityUid? Source;
    public readonly OxydDamage[] FinalDamages;
    public readonly float TotalApplied;

    public OxydDamageAppliedEvent(
        EntityUid target,
        OxydLimb limb,
        EntityUid? origin,
        EntityUid? source,
        OxydDamage[] finalDamages,
        float totalApplied)
    {
        Target = target;
        Limb = limb;
        Origin = origin;
        Source = source;
        FinalDamages = finalDamages;
        TotalApplied = totalApplied;
    }
}

[ByRefEvent]
public readonly struct OxydDamageChangedEvent
{
    public readonly EntityUid Target;
    public readonly OxydLimb Limb;
    public readonly float TotalDamage;
    public readonly float Delta;
    public readonly EntityUid? Origin;
    public readonly EntityUid? Source;
    public readonly bool DamageIncreased;
    public readonly bool InterruptsDoAfters;

    public OxydDamageChangedEvent(
        EntityUid target,
        OxydLimb limb,
        float totalDamage,
        float delta = 0f,
        EntityUid? origin = null,
        EntityUid? source = null,
        bool interruptsDoAfters = true)
    {
        Target = target;
        Limb = limb;
        TotalDamage = totalDamage;
        Delta = delta;
        Origin = origin;
        Source = source;
        DamageIncreased = delta > 0f;
        InterruptsDoAfters = interruptsDoAfters;
    }
}
