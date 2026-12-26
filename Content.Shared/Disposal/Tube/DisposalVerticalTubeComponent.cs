using Robust.Shared.Audio;
using Robust.Shared.GameStates;

namespace Content.Shared.Disposal.Tube;

/// <summary>
/// Marks a disposal tube as a vertical cross-deck chute or pass-through shaft connecting
/// aligned tiles on <c>z + VerticalOffset</c> across decks.
/// </summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
public sealed partial class DisposalVerticalTubeComponent : Component
{
    /// <summary>
    /// Direction of vertical transfer when entered horizontally:
    /// <c>+1</c> (up), <c>-1</c> (down), or <c>0</c> (middle pass-through shaft continuing holder's current vertical travel).
    /// </summary>
    [DataField, AutoNetworkedField]
    public int VerticalOffset;

    /// <summary>
    /// If true, holders arriving vertically continue traveling straight through in <c>VerticalTravelDir</c>
    /// to the next deck instead of diverting out a horizontal port.
    /// </summary>
    [DataField, AutoNetworkedField]
    public bool PassThrough;

    /// <summary>
    /// Pneumatic transit sound played when a disposal holder enters a vertical shaft.
    /// </summary>
    [DataField]
    public SoundSpecifier VerticalTransitSound = new SoundPathSpecifier("/Audio/Effects/clang.ogg", AudioParams.Default.WithVolume(-6f));
}
