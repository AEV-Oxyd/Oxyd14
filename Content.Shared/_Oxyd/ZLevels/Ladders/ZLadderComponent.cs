using Robust.Shared.Audio;
using Robust.Shared.GameStates;

namespace Content.Shared._Oxyd.ZLevels.Ladders;

/// <summary>
/// Cross-Z vertical access ladder connecting aligned decks (<c>z - 1</c> and/or <c>z + 1</c>)
/// within a <c>MultiZGridComponent</c> assembly. Automatically links to aligned ladders on adjacent decks
/// and supports clicking / <c>ActivateInWorld</c>, Climb Up / Climb Down verbs, cross-Z pulling, and NPC path portals.
/// </summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
public sealed partial class ZLadderComponent : Component
{
    /// <summary>
    /// Whether users can climb upward from this ladder to a linked ladder on <c>z + 1</c>.
    /// </summary>
    [DataField, AutoNetworkedField]
    public bool CanClimbUp = true;

    /// <summary>
    /// Whether users can climb downward from this ladder to a linked ladder on <c>z - 1</c>.
    /// </summary>
    [DataField, AutoNetworkedField]
    public bool CanClimbDown = true;

    /// <summary>
    /// Auto-linked ladder entity on <c>z + 1</c>, if present.
    /// </summary>
    [DataField, AutoNetworkedField]
    public EntityUid? LinkedUp;

    /// <summary>
    /// Auto-linked ladder entity on <c>z - 1</c>, if present.
    /// </summary>
    [DataField, AutoNetworkedField]
    public EntityUid? LinkedDown;

    /// <summary>
    /// Sound played when climbing this ladder.
    /// </summary>
    [DataField]
    public SoundSpecifier? ClimbSound = new SoundPathSpecifier("/Audio/Effects/metal_scrape1.ogg");

    /// <summary>
    /// Server-only NPC <c>PathPortal</c> handle linking this ladder to <see cref="LinkedUp"/> (-1 when unregistered).
    /// </summary>
    [ViewVariables]
    public int PathPortalUpHandle = -1;
}

/// <summary>
/// Raised locally whenever a <see cref="ZLadderComponent"/> vertical pair links or unlinks.
/// </summary>
[ByRefEvent]
public readonly record struct ZLadderLinkChangedEvent(
    EntityUid LowerLadder,
    EntityUid? UpperLadder,
    bool Linked);

/// <summary>
/// Tracks a player's preferred ladder peek direction (+1 up vs -1 down) when standing on a 3-deck
/// bidirectional ladder connected to both above and below decks.
/// </summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
public sealed partial class ZLadderPeekerComponent : Component
{
    [DataField, AutoNetworkedField]
    public sbyte PreferredPeekDir = -1;
}
