using Content.Shared.Actions;
using Content.Shared.DoAfter;
using Robust.Shared.Serialization;

namespace Content.Shared._Oxyd.NeoTheology.Events;

/// <summary>
/// Eris last_shelter.dm request_player(): a ghost accepts the Last Shelter's offer
/// to be cloned as an NT disciple. Raised by the temporary offer action.
/// </summary>
public sealed partial class LastShelterOfferActionEvent : InstantActionEvent;

[ByRefEvent]
public readonly record struct NeoTheologyRevelationEvent(EntityUid User, EntityUid Target);

[ByRefEvent]
public record struct NeoTheologyCrusadeEvent(bool Handled = false);

[Serializable, NetSerializable]
public sealed partial class SwordOfTruthFlashEvent : SimpleDoAfterEvent;
