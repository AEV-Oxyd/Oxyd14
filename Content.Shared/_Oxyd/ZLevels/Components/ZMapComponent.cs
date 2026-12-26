using Robust.Shared.GameStates;

namespace Content.Shared._Oxyd.ZLevels.Components;

/// <summary>
/// Attached to each <c>MapComponent</c> entity participating in a <see cref="ZMapNetworkComponent"/> stack.
/// </summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
public sealed partial class ZMapComponent : Component
{
    [DataField, AutoNetworkedField]
    public EntityUid NetworkUid;

    [DataField, AutoNetworkedField]
    public int Depth;

    [DataField, AutoNetworkedField]
    public EntityUid? MapAbove;

    [DataField, AutoNetworkedField]
    public EntityUid? MapBelow;

    /// <summary>
    /// Optional human-readable label for UI / consoles / alerts (e.g. "Deck +1 (Bridge)").
    /// </summary>
    [DataField, AutoNetworkedField]
    public string? DeckName;
}
