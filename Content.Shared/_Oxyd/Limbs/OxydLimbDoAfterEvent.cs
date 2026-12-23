using Content.Shared.DoAfter;
using Robust.Shared.Serialization;

namespace Content.Shared._Oxyd.Limbs;

/// <summary>
/// Base DoAfter event that preserves the <see cref="OxydLimb"/> flags captured when the interaction began.
/// </summary>
[Serializable, NetSerializable]
public abstract partial class OxydLimbDoAfterEvent : SimpleDoAfterEvent
{
    public OxydLimb TargetLimbs = OxydLimb.Chest;
    public OxydLimb UsingLimbs = OxydLimb.Arms;
}
