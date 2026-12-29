using Robust.Shared.GameStates;

namespace Content.Shared._Oxyd.ZLevels.Components;

/// <summary>
/// Attached to each member <c>MapGridComponent</c> belonging to a <see cref="MultiZGridComponent"/> assembly.
/// Enables O(1) tile-aligned lookups to <see cref="GridAbove"/> and <see cref="GridBelow"/>
/// regardless of ship velocity or rotation.
/// </summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
public sealed partial class MultiZGridDeckComponent : Component
{
    [DataField, AutoNetworkedField]
    public EntityUid AssemblyUid;

    [DataField, AutoNetworkedField]
    public int Depth;

    [DataField, AutoNetworkedField]
    public EntityUid? GridAbove;

    [DataField, AutoNetworkedField]
    public EntityUid? GridBelow;

    /// <summary>
    /// True only on legacy 2D grids promoted on-the-fly during gameplay/mapping so expanding a pressurized
    /// single-deck grid does not instantaneously expose every existing interior tile to outer-space vacuum.
    /// Explicit OpenSpace/StairwellOpen cutouts on Deck(z+1) still open vertical airflow normally.
    /// </summary>
    [DataField, AutoNetworkedField]
    public bool ImplicitCeiling;
}
