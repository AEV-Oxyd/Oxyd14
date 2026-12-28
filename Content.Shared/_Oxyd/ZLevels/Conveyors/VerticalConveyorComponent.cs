using Robust.Shared.GameStates;

namespace Content.Shared._Oxyd.ZLevels.Conveyors;

/// <summary>
/// 1x1 powered vertical item elevator conveyor that smoothly lifts or lowers cargo
/// to a paired aligned <see cref="VerticalConveyorComponent"/> on <c>z + VerticalOffset</c>.
/// </summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
public sealed partial class VerticalConveyorComponent : Component
{
    /// <summary>
    /// Vertical transfer offset (<c>+1</c> up or <c>-1</c> down).
    /// </summary>
    [DataField, AutoNetworkedField]
    public int VerticalOffset = 1;

    /// <summary>
    /// Speed of vertical elevation in decks per second.
    /// </summary>
    [DataField, AutoNetworkedField]
    public float LiftSpeed = 2.0f;

    /// <summary>
    /// Whether the underlying <c>ConveyorComponent</c> must be powered and active to lift cargo.
    /// </summary>
    [DataField, AutoNetworkedField]
    public bool RequirePower = true;
}

/// <summary>
/// Active component marker attached to cargo currently riding a <see cref="VerticalConveyorComponent"/>
/// between decks. Strictly follows the Active Component pattern (zero polling of idle conveyors).
/// </summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
public sealed partial class ActiveVerticalConveyorCargoComponent : Component
{
    [AutoNetworkedField]
    public EntityUid SourceConveyor;

    [AutoNetworkedField]
    public EntityUid TargetConveyor;

    [AutoNetworkedField]
    public int VerticalOffset;

    [AutoNetworkedField]
    public float Elapsed;

    [AutoNetworkedField]
    public float Duration;
}
