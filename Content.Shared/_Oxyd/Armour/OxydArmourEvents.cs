using Content.Shared._Oxyd.Damage;
using Content.Shared._Oxyd.Limbs;

namespace Content.Shared._Oxyd.Armour;

public readonly record struct OxydArmourPieceResult(
    EntityUid Piece,
    float PreviousHealth,
    float NewHealth,
    float TotalDegradation);

public readonly record struct OxydArmourCalculationResult(
    OxydDamage[] RemainingDamages,
    float TotalBlocked,
    float TotalDegraded);

[ByRefEvent]
public readonly struct OxydArmourDegradedEvent
{
    public readonly EntityUid Piece;
    public readonly OxydLimb Limb;
    public readonly float PreviousHealth;
    public readonly float NewHealth;

    public OxydArmourDegradedEvent(EntityUid piece, OxydLimb limb, float previousHealth, float newHealth)
    {
        Piece = piece;
        Limb = limb;
        PreviousHealth = previousHealth;
        NewHealth = newHealth;
    }
}

[ByRefEvent]
public readonly struct OxydArmourBrokenEvent
{
    public readonly EntityUid Piece;
    public readonly OxydLimb Limb;

    public OxydArmourBrokenEvent(EntityUid piece, OxydLimb limb)
    {
        Piece = piece;
        Limb = limb;
    }
}
