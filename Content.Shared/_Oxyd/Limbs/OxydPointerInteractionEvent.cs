using Robust.Shared.Map;
using Robust.Shared.Serialization;

namespace Content.Shared._Oxyd.Limbs;

[Serializable, NetSerializable]
public enum OxydPointerInteractionKind : byte
{
    Use = 0,
    AltUse = 1,
    ActivateInWorld = 2,
}

/// <summary>
/// Stateless client -> server predictive world interaction event carrying the client's
/// currently selected <see cref="OxydLimb"/> flags without storing limb selection server-side.
/// </summary>
[Serializable, NetSerializable]
public sealed class OxydPointerInteractionEvent : EntityEventArgs
{
    public OxydPointerInteractionKind Kind;
    public NetCoordinates Coordinates;
    public NetEntity Target;
    public OxydLimb TargetLimbs;
    public OxydLimb UsingLimbs;

    public OxydPointerInteractionEvent(
        OxydPointerInteractionKind kind,
        NetCoordinates coordinates,
        NetEntity target,
        OxydLimb targetLimbs,
        OxydLimb usingLimbs = OxydLimb.Arms)
    {
        Kind = kind;
        Coordinates = coordinates;
        Target = target;
        TargetLimbs = targetLimbs;
        UsingLimbs = usingLimbs;
    }
}
