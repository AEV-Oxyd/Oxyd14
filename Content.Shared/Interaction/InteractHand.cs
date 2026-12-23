using Content.Shared._Oxyd.Limbs;
using JetBrains.Annotations;

namespace Content.Shared.Interaction;

/// <summary>
///     Raised directed on a target entity when it is interacted with by a user with an empty hand.
/// </summary>
[PublicAPI]
public sealed class InteractHandEvent : HandledEntityEventArgs
{
    /// <summary>
    ///     Entity that triggered the interaction.
    /// </summary>
    public EntityUid User { get; }

    /// <summary>
    ///     Entity that was interacted on.
    /// </summary>
    public EntityUid Target { get; }

    public OxydLimb TargetLimbs { get; }
    public OxydLimb UsingLimbs { get; }

    public InteractHandEvent(EntityUid user, EntityUid target, OxydLimb targetLimbs = OxydLimb.Chest, OxydLimb usingLimbs = OxydLimb.Arms)
    {
        User = user;
        Target = target;
        TargetLimbs = targetLimbs;
        UsingLimbs = usingLimbs;
    }
}

/// <summary>
/// Raised directed on the user when they interact with an entity with an empty hand.
/// </summary>
[PublicAPI]
public sealed class UserInteractHandEvent : HandledEntityEventArgs
{
    /// <summary>
    ///     Entity that triggered the interaction.
    /// </summary>
    public EntityUid User { get; }

    /// <summary>
    ///     Entity that was interacted on.
    /// </summary>
    public EntityUid Target { get; }

    public OxydLimb TargetLimbs { get; }
    public OxydLimb UsingLimbs { get; }

    public UserInteractHandEvent(EntityUid user, EntityUid target, OxydLimb targetLimbs = OxydLimb.Chest, OxydLimb usingLimbs = OxydLimb.Arms)
    {
        User = user;
        Target = target;
        TargetLimbs = targetLimbs;
        UsingLimbs = usingLimbs;
    }
}

/// <summary>
/// Raised on the user before interacting on an entity with bare hand.
/// Interaction is cancelled if this event is handled, so set it to true if you do custom interaction logic.
/// </summary>
public sealed class BeforeInteractHandEvent : HandledEntityEventArgs
{
    public EntityUid Target { get; }

    public OxydLimb TargetLimbs { get; }
    public OxydLimb UsingLimbs { get; }

    public BeforeInteractHandEvent(EntityUid target, OxydLimb targetLimbs = OxydLimb.Chest, OxydLimb usingLimbs = OxydLimb.Arms)
    {
        Target = target;
        TargetLimbs = targetLimbs;
        UsingLimbs = usingLimbs;
    }
}
