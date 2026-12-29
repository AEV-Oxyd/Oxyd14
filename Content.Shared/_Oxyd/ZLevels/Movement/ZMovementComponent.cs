using Content.Shared.Actions;
using Content.Shared.DoAfter;
using Robust.Shared.GameStates;
using Robust.Shared.Map;
using Robust.Shared.Prototypes;
using Robust.Shared.Serialization;

namespace Content.Shared._Oxyd.ZLevels.Movement;

/// <summary>
/// Grants living mobs vertical Z-level movement actions (magboots wall-climbing, jetpack 0G flight,
/// zero-G floor push-off boost, climb-up from elevated supports while looking up, and drag-down onto climbables).
/// </summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
public sealed partial class ZMovementComponent : Component
{
    [DataField]
    public EntProtoId MoveUpAction = "ActionZMoveUp";

    [DataField, AutoNetworkedField]
    public EntityUid? MoveUpActionEntity;

    [DataField]
    public EntProtoId MoveDownAction = "ActionZMoveDown";

    [DataField, AutoNetworkedField]
    public EntityUid? MoveDownActionEntity;

    [DataField]
    public float MagbootsClimbDelay = 0.75f;

    [DataField]
    public float SupportClimbUpDelay = 1.0f;

    [DataField]
    public float ClimbDownOntoSupportDelay = 1.5f;
}

public enum ZMoveMethod : byte
{
    None = 0,
    Jetpack = 1,
    Magboots = 2,
    ZeroGFloorBoost = 3,
}

public sealed partial class ZMoveUpActionEvent : InstantActionEvent;
public sealed partial class ZMoveDownActionEvent : InstantActionEvent;

[Serializable, NetSerializable]
public sealed class ZMoveRequestEvent(int deltaZ) : EntityEventArgs
{
    public int DeltaZ = deltaZ;
}

[Serializable, NetSerializable]
public sealed class ZClimbUpTileRequestEvent(NetCoordinates targetCoordinates) : EntityEventArgs
{
    public NetCoordinates TargetCoordinates = targetCoordinates;
}

[Serializable, NetSerializable]
public sealed partial class ZMoveDoAfterEvent : SimpleDoAfterEvent
{
    public int DeltaZ;
    public ZMoveMethod Method;
    public NetCoordinates? TargetCoordinates;

    public ZMoveDoAfterEvent() { }

    public ZMoveDoAfterEvent(int deltaZ, ZMoveMethod method, NetCoordinates? targetCoordinates = null)
    {
        DeltaZ = deltaZ;
        Method = method;
        TargetCoordinates = targetCoordinates;
    }
}

[Serializable, NetSerializable]
public sealed partial class ZClimbDownOntoClimbableDoAfterEvent : SimpleDoAfterEvent
{
    public NetEntity SupportTarget;

    public ZClimbDownOntoClimbableDoAfterEvent() { }

    public ZClimbDownOntoClimbableDoAfterEvent(NetEntity supportTarget)
    {
        SupportTarget = supportTarget;
    }
}

/// <summary>
/// Raised by <c>FloorTileSystem</c> when placing a space-supporting tile off-grid on a Z-level map,
/// allowing server Z-level construction to snap/expand an adjacent deck grid (enforcing the 6-level limit)
/// instead of spawning a disconnected floating grid.
/// </summary>
[ByRefEvent]
public record struct FloorTileOffGridZExpandEvent(
    EntityUid User,
    MapCoordinates LocationMap,
    EntityUid? ResolvedGrid = null,
    bool Cancelled = false,
    string? CancelReason = null);
