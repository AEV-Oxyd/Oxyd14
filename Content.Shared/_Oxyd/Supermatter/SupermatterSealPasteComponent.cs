using Robust.Shared.Audio;
using Robust.Shared.GameStates;

namespace Content.Shared._Oxyd.Supermatter;

/// <summary>
/// Seal paste used up close on a cracking supermatter crystal to fight against cracking progression.
/// </summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
public sealed partial class SupermatterSealPasteComponent : Component
{
    /// <summary>
    /// Number of remaining seal paste applications before the container is depleted.
    /// </summary>
    [DataField, AutoNetworkedField]
    public int UsesRemaining = 5;

    /// <summary>
    /// How many seconds of cracking progress each application removes (can regress stages).
    /// </summary>
    [DataField]
    public float CrackSecondsHealed = 120f;

    /// <summary>
    /// Amount of overcharge shaved off each frequency when applying seal paste.
    /// </summary>
    [DataField]
    public float ChargeReduction = 12f;

    /// <summary>
    /// DoAfter duration in seconds to apply seal paste to the crystal.
    /// </summary>
    [DataField]
    public float ApplyDelay = 2.5f;

    [DataField]
    public SoundSpecifier ApplySound = new SoundPathSpecifier("/Audio/Items/hiss.ogg");
}

/// <summary>
/// Marker component for protective gear (such as specialized supermatter handling gloves)
/// that prevents annihilation when touching or working on a supermatter crystal.
/// </summary>
[RegisterComponent, NetworkedComponent]
public sealed partial class SupermatterProofComponent : Component;
