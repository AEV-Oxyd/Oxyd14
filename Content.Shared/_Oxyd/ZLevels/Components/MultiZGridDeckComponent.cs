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
}
