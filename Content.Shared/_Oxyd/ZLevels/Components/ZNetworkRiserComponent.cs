using Robust.Shared.GameStates;

namespace Content.Shared._Oxyd.ZLevels.Components;

/// <summary>
/// Physical cross-deck fiber optic riser trunk connecting Oxyd <c>NetworkRouterSystem</c>
/// routers and wired <c>DeviceNetwork</c> grids across adjacent Z-levels.
/// Standard deck routers remain strictly deck-local; severing/unanchoring/destroying a riser
/// immediately partitions the multi-deck router topology and tears down cross-deck routes.
/// </summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
public sealed partial class ZNetworkRiserComponent : Component
{
    [DataField, AutoNetworkedField]
    public bool Up = true;

    [DataField, AutoNetworkedField]
    public bool Down = true;

    /// <summary>
    /// Whether the fiber core is intact. Can be cut/sabotaged or EMP-severed without deleting the riser.
    /// </summary>
    [DataField, AutoNetworkedField]
    public bool Intact = true;
}
