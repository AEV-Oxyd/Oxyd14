using System.Numerics;
using Content.Shared._Oxyd.ZLevels.Components;
using Content.Shared._Oxyd.ZLevels.Events;
using Content.Shared.Movement.Pulling.Components;
using Content.Shared.Movement.Pulling.Systems;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Network;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Systems;
using Robust.Shared.Timing;

namespace Content.Shared._Oxyd.ZLevels.Systems;

/// <summary>
/// Preserves active entity pulls across Z-level transitions (e.g. pulling a crate or injured crewmember
/// up or down stairs). Because Box2D distance joints cannot span <c>MapId</c>s, captures the pulled
/// entity on <see cref="ZLevelBeforeMapMoveEvent"/>, moves it alongside the puller onto the destination
/// deck (preserving ship-local coordinates on <c>MultiZGrid</c>), and re-establishes the pull on
/// <see cref="ZLevelAfterMapMoveEvent"/>.
/// </summary>
public sealed partial class ZPullingSystem : EntitySystem
{
    [Dependency] private IGameTiming _timing = default!;
    [Dependency] private INetManager _net = default!;
    [Dependency] private PullingSystem _pulling = default!;
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private SharedPhysicsSystem _physics = default!;
    [Dependency] private SharedZLevelsSystem _zLevels = default!;

    private EntityQuery<PullerComponent> _pullerQuery;
    private EntityQuery<PullableComponent> _pullableQuery;
    private EntityQuery<PhysicsComponent> _physQuery;
    private EntityQuery<ZPhysicsComponent> _zPhysQuery;
    private EntityQuery<TransformComponent> _xformQuery;

    private readonly Dictionary<EntityUid, EntityUid> _pendingCrossZPulls = new();

    public override void Initialize()
    {
        base.Initialize();

        _pullerQuery = GetEntityQuery<PullerComponent>();
        _pullableQuery = GetEntityQuery<PullableComponent>();
        _physQuery = GetEntityQuery<PhysicsComponent>();
        _zPhysQuery = GetEntityQuery<ZPhysicsComponent>();
        _xformQuery = GetEntityQuery<TransformComponent>();
    }

    [SubscribeLocalEvent]
    private void OnBeforePullerMapMove(Entity<PullerComponent> ent, ref ZLevelBeforeMapMoveEvent args)
    {
        if (args.Cancelled)
            return;

        if (_net.IsClient && (!_physQuery.TryComp(ent.Owner, out var pullerPhys) || !pullerPhys.Predict))
            return;

        if (ent.Comp.Pulling is not { } pulledUid || TerminatingOrDeleted(pulledUid))
            return;

        if (!_pullableQuery.TryComp(pulledUid, out var pullable))
            return;

        // Break Box2D cross-map joint cleanly before map transition; reattach in OnAfterPullerMapMove
        _pendingCrossZPulls[ent.Owner] = pulledUid;
        _pulling.TryStopPull(pulledUid, pullable, ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnAfterPullerMapMove(Entity<PullerComponent> ent, ref ZLevelAfterMapMoveEvent args)
    {
        if (_net.IsClient && (!_physQuery.TryComp(ent.Owner, out var pullerPhys) || !pullerPhys.Predict))
            return;

        if (!_pendingCrossZPulls.Remove(ent.Owner, out var pulledUid) || TerminatingOrDeleted(pulledUid))
            return;

        if (!_xformQuery.TryComp(ent.Owner, out var pullerXform) ||
            !_xformQuery.TryComp(pulledUid, out var pulledXform))
        {
            return;
        }

        // Preserve ship-local grid parenting when moving between aligned MultiZGrid decks
        if (pullerXform.GridUid is { } destGrid && pullerXform.ParentUid == destGrid)
        {
            _transform.SetCoordinates(pulledUid, pulledXform, new EntityCoordinates(destGrid, pullerXform.LocalPosition), pulledXform.LocalRotation);
        }
        else if (TryComp<MapComponent>(args.NewMap, out var newMapComp))
        {
            var worldPos = _transform.GetWorldPosition(pullerXform);
            _transform.SetMapCoordinates(pulledUid, new MapCoordinates(worldPos, newMapComp.MapId));
        }

        if (_physQuery.TryComp(pulledUid, out var phys))
            _physics.SetLinearVelocity(pulledUid, Vector2.Zero, body: phys);

        // Mirror the puller's stair transition lock so a pulled crate/mob arriving on ZStairUpper or
        // ZStairLower does not immediately bounce back onto the previous deck.
        if (_zPhysQuery.TryComp(ent.Owner, out var pullerZPhys) &&
            _zPhysQuery.TryComp(pulledUid, out var pulledZPhys))
        {
            pulledZPhys.LocalPosition = pullerZPhys.LocalPosition;
            pulledZPhys.Velocity = 0f;
            pulledZPhys.DecksFallen = 0;
            pulledZPhys.CachedGroundHeight = pullerZPhys.CachedGroundHeight;
            pulledZPhys.CachedStickyGround = pullerZPhys.CachedStickyGround;
            pulledZPhys.AscendingStair = args.NewDepth > args.OldDepth;
            pulledZPhys.DescendingStair = args.NewDepth < args.OldDepth;
            pulledZPhys.LastStairTransitionDir = (sbyte) (args.NewDepth > args.OldDepth ? 1 : -1);
            pulledZPhys.LastStairTransitionTime = _timing.CurTime;
            Dirty(pulledUid, pulledZPhys);
        }

        _pulling.TryStartPull(ent.Owner, pulledUid);
    }
}
