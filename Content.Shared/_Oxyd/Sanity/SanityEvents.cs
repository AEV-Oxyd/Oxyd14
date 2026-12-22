using Content.Shared._Oxyd.Skills;
using Robust.Shared.Prototypes;
using Robust.Shared.Serialization;

namespace Content.Shared._Oxyd.Sanity;

/// <summary>
/// Raised locally on an entity when it gains skills via internal focus rather than an oddity.
/// </summary>
[ByRefEvent]
public readonly record struct FocusedInternallyEvent(Dictionary<ProtoId<SkillPrototype>, int> Skills);

/// <summary>
/// Sent from client to server when the player requests to focus their insight/rest.
/// </summary>
[Serializable, NetSerializable]
public sealed class RequestInternalFocusEvent : EntityEventArgs;
