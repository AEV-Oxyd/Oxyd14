using Robust.Shared.Audio;
using Robust.Shared.GameStates;

namespace Content.Shared._Oxyd.Supermatter;

/// <summary>
/// Configurable light-frequency emitter dedicated to charging a <see cref="SupermatterCrystalComponent"/>.
/// Leaves the vanilla Singularity/Tesla emitter untouched.
/// </summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
public sealed partial class SupermatterEmitterComponent : Component
{
    /// <summary>
    /// Currently configured light frequency.
    /// </summary>
    [DataField, AutoNetworkedField]
    public SupermatterFrequency Frequency = SupermatterFrequency.Yellow;

    /// <summary>
    /// Time in seconds between emitted frequency beams while operating.
    /// </summary>
    [DataField]
    public float FireInterval = 1.4f;

    /// <summary>
    /// Projectile speed in meters per second.
    /// </summary>
    [DataField]
    public float ProjectileSpeed = 24f;

    /// <summary>
    /// Accumulator for periodic beam firing.
    /// </summary>
    public float FireAccumulator;

    [DataField]
    public SoundSpecifier FireSound = new SoundPathSpecifier("/Audio/Weapons/emitter.ogg")
    {
        Params = AudioParams.Default.WithVolume(-2f),
    };
}

/// <summary>
/// Active marker component for supermatter emitters that are currently operating (turned on and powered).
/// </summary>
[RegisterComponent]
public sealed partial class ActiveSupermatterEmitterComponent : Component;
