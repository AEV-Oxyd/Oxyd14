using System.Numerics;
using Robust.Shared.GameStates;
using Robust.Shared.Map;

namespace Content.Shared._Oxyd.ZLevels.Components;

/// <summary>
/// Attached to an item thrown at an open-space tile on a Z-map so that when the throw reaches
/// the target open-space coordinates it arrests horizontal slide and drops cleanly into the deck below.
/// </summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
public sealed partial class ZThrowDropTargetComponent : Component
{
    /// <summary>
    /// Map on which the throw was initiated.
    /// </summary>
    [DataField, AutoNetworkedField]
    public MapId SourceMapId = MapId.Nullspace;

    /// <summary>
    /// Clamped world-space open-floor target where the throw should terminate and drop below.
    /// </summary>
    [DataField, AutoNetworkedField]
    public Vector2 TargetWorldPos;

    /// <summary>
    /// Expected horizontal flight duration (seconds) to reach <see cref="TargetWorldPos"/>.
    /// </summary>
    [DataField, AutoNetworkedField]
    public float ExpectedFlyTime = 0.25f;
}
