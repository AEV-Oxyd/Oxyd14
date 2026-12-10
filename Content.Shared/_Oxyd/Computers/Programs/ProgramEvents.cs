using Content.Shared._Oxyd.Computers.Packets;
using Content.Shared.DeviceLinking;
using Robust.Shared.Prototypes;

namespace Content.Shared._Oxyd.Computers.Programs;

/// <summary>
/// Raised locally on a program entity when it has been booted or launched inside a computer.
/// </summary>
[ByRefEvent]
public readonly record struct ProgramStartupEvent(EntityUid ComputerUid, EntityUid ProgramUid);

/// <summary>
/// Raised locally on a program entity when it becomes the active foreground program.
/// </summary>
[ByRefEvent]
public readonly record struct ProgramActivatedEvent(EntityUid ComputerUid, EntityUid ProgramUid);

/// <summary>
/// Raised locally on a program entity when it is backgrounded/deactivated.
/// </summary>
[ByRefEvent]
public readonly record struct ProgramDeactivatedEvent(EntityUid ComputerUid, EntityUid ProgramUid);

/// <summary>
/// Raised locally on a program entity right before it is terminated and deleted.
/// </summary>
[ByRefEvent]
public readonly record struct ProgramTerminatedEvent(EntityUid ComputerUid, EntityUid ProgramUid);

/// <summary>
/// Raised on running program entities whenever a DeviceLink signal/packet arrives
/// either on the computer itself or mirrored from the host machine it represents.
/// </summary>
[ByRefEvent]
public readonly record struct ProgramDeviceLinkReceivedEvent(
    EntityUid ComputerUid,
    EntityUid SourceEntity,
    string Port,
    EntityUid? Trigger,
    ComputerDeviceLinkPayload? DeviceLinkPayload,
    ComputerPacket? Packet,
    bool? BoolSignal);

/// <summary>
/// Relays physical world interactions from a host device (e.g., PDA InteractUsing or AfterInteract)
/// down to active programs running inside its embedded computer.
/// </summary>
[ByRefEvent]
public record struct ProgramRelayedEvent<TEvent>(EntityUid ComputerUid, TEvent Args) where TEvent : notnull;


/// <summary>
/// Broadcast on the server when a <see cref="ComputerPacket"/> arrives at an
/// <see cref="EmbeddedComputerHostComponent"/> or <see cref="OxydComputerComponent"/> DeviceLink sink port.
/// </summary>
public readonly record struct ComputerSinkPacketReceivedEvent(
    EntityUid ComputerUid,
    EntityUid ReceiverUid,
    string Port,
    ComputerPacket Packet);

/// <summary>
/// Raised by an embedded computer host on its computer entity whenever any item interacts with the host.
/// Hardware systems (such as card readers/scanners or hardware module installers) inspect the item and set
/// <see cref="Handled"/> and <see cref="StopInteraction"/> (e.g. passive scanner interactions set
/// <see cref="StopInteraction"/> to <c>false</c> so subsequent probe/tool interactions can still execute).
/// </summary>
[ByRefEvent]
public record struct ComputerItemInteract(EntityUid ComputerUid, EntityUid HostUid, EntityUid Used, EntityUid User)
{
    public bool Handled;
    public bool StopInteraction;
}

/// <summary>
/// Raised on a computer's boot OS program inside <c>OxydComputerSystem.RelayEvent&lt;TEvent&gt;</c>
/// so the OS can decide whether to forward the event to running programs and/or higher up the hierarchy chain.
/// </summary>
[ByRefEvent]
public record struct OsRelayEventIntercept<TEvent>(
    EntityUid ComputerUid,
    TEvent Event,
    bool RelayToPrograms,
    bool RelayToParent) where TEvent : notnull;

/// <summary>
/// Raised locally on a computer's BootProgram whenever the active foreground child program changes or closes.
/// </summary>
[ByRefEvent]
public readonly record struct OsActiveChildChangedEvent(
    EntityUid ComputerUid,
    EntityUid? ActiveChildProgram,
    bool FromClose = false);

/// <summary>
/// Raised on the active program of a computer after an ID card was read by card scanner / card slot hardware.
/// Programs must only act on swiped / inserted cards through this event.
/// </summary>
[ByRefEvent]
public record struct ProgramCardScannedEvent(
    EntityUid ComputerUid,
    EntityUid HostUid,
    EntityUid Card,
    EntityUid User,
    EntityUid Reader,
    bool Retained)
{
    public bool Handled;
}
