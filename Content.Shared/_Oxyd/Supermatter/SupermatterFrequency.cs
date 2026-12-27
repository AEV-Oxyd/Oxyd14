using Content.Shared.DoAfter;
using Robust.Shared.Serialization;

namespace Content.Shared._Oxyd.Supermatter;

[Serializable, NetSerializable]
public enum SupermatterFrequency : byte
{
    Purple = 0,
    Blue = 1,
    Yellow = 2,
    Orange = 3,
    Red = 4,
    Brown = 5,
    Universal = 6,
}

[Serializable, NetSerializable]
public enum SupermatterVisuals : byte
{
    CrackStage,
}

[Serializable, NetSerializable]
public enum SupermatterVisualLayers : byte
{
    Base,
    Cracks,
}

[Serializable, NetSerializable]
public sealed partial class SupermatterSealDoAfterEvent : SimpleDoAfterEvent;
