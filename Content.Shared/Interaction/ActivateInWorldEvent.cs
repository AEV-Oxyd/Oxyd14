using Content.Shared._Oxyd.Limbs;
using JetBrains.Annotations;

namespace Content.Shared.Interaction;

/// <summary>
///     Raised when an entity is activated in the world.
/// </summary>
[PublicAPI]
public sealed class ActivateInWorldEvent : HandledEntityEventArgs
{
    /// <summary>
    ///     Entity that activated the target world entity.
    /// </summary>
    public EntityUid User { get; }

    /// <summary>
    ///     Entity that was activated in the world.
    /// </summary>
    public EntityUid Target { get; }

    /// <summary>
    ///     Whether or not <see cref="User"/> can perform complex interactions or only basic ones.
    /// </summary>
    public bool Complex;

    /// <summary>
    ///     Set to true when the activation is logged by a specific logger.
    /// </summary>
    public bool WasLogged { get; set; }

    public OxydLimb TargetLimbs { get; }
    public OxydLimb UsingLimbs { get; }

    public ActivateInWorldEvent(EntityUid user, EntityUid target, bool complex, OxydLimb targetLimbs = OxydLimb.Chest, OxydLimb usingLimbs = OxydLimb.Arms)
    {
        User = user;
        Target = target;
        Complex = complex;
        TargetLimbs = targetLimbs;
        UsingLimbs = usingLimbs;
    }
}

/// <summary>
/// Event raised on the user when it activates something in the world
/// </summary>
[PublicAPI]
public sealed class UserActivateInWorldEvent : HandledEntityEventArgs
{
    /// <summary>
    ///     Entity that activated the target world entity.
    /// </summary>
    public EntityUid User { get; }

    /// <summary>
    ///     Entity that was activated in the world.
    /// </summary>
    public EntityUid Target { get; }

    /// <summary>
    ///     Whether or not <see cref="User"/> can perform complex interactions or only basic ones.
    /// </summary>
    public bool Complex;

    public OxydLimb TargetLimbs { get; }
    public OxydLimb UsingLimbs { get; }

    public UserActivateInWorldEvent(EntityUid user, EntityUid target, bool complex, OxydLimb targetLimbs = OxydLimb.Chest, OxydLimb usingLimbs = OxydLimb.Arms)
    {
        User = user;
        Target = target;
        Complex = complex;
        TargetLimbs = targetLimbs;
        UsingLimbs = usingLimbs;
    }
}
