using System.Numerics;
using Content.Shared._Oxyd.ZLevels.Components;
using Content.Shared._Oxyd.ZLevels.Systems;
using Content.Shared.Conveyor;
using Robust.Shared.Containers;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Network;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Events;
using Robust.Shared.Physics.Systems;
using Robust.Shared.Timing;

namespace Content.Shared._Oxyd.ZLevels.Conveyors;

/// <summary>
/// Active-component vertical item elevator system for 1x1 <see cref="VerticalConveyorComponent"/> shafts.
/// Inclined <c>ConveyorRamp</c> belts work natively via <see cref="ZLevelHighGroundComponent"/> +
/// <see cref="SharedZPhysicsSystem"/>; this system handles compact vertical elevators without polling idle belts.
/// </summary>
public sealed partial class SharedVerticalConveyorSystem : EntitySystem
{
    [Dependency] private IGameTiming _timing = default!;
    [Dependency] private INetManager _net = default!;
    [Dependency] private SharedMapSystem _map = default!;
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private SharedPhysicsSystem _physics = default!;
    [Dependency] private SharedContainerSystem _containers = default!;
    [Dependency] private SharedZLevelsSystem _zLevels = default!;

    private EntityQuery<ConveyorComponent> _conveyorQuery;
    private EntityQuery<VerticalConveyorComponent> _vConveyorQuery;
    private EntityQuery<ActiveVerticalConveyorCargoComponent> _activeCargoQuery;
    private EntityQuery<ZPhysicsComponent> _zPhysQuery;
    private EntityQuery<PhysicsComponent> _physQuery;
    private EntityQuery<MapGridComponent> _gridQuery;
    private EntityQuery<TransformComponent> _xformQuery;

    private readonly List<EntityUid> _finishedCargo = new();

    public override void Initialize()
    {
        base.Initialize();

        _conveyorQuery = GetEntityQuery<ConveyorComponent>();
        _vConveyorQuery = GetEntityQuery<VerticalConveyorComponent>();
        _activeCargoQuery = GetEntityQuery<ActiveVerticalConveyorCargoComponent>();
        _zPhysQuery = GetEntityQuery<ZPhysicsComponent>();
        _physQuery = GetEntityQuery<PhysicsComponent>();
        _gridQuery = GetEntityQuery<MapGridComponent>();
        _xformQuery = GetEntityQuery<TransformComponent>();
    }

    [SubscribeLocalEvent]
    private void OnVerticalConveyorCollide(Entity<VerticalConveyorComponent> ent, ref StartCollideEvent args)
    {
        if (_timing.ApplyingState)
            return;

        if (!args.OtherFixture.Hard || args.OtherBody.BodyType == BodyType.Static)
            return;

        var cargoUid = args.OtherEntity;
        if (_activeCargoQuery.HasComp(cargoUid) || _containers.IsEntityInContainer(cargoUid))
            return;

        if (!CanLift(ent))
            return;

        if (!TryFindTargetConveyor(ent, out var targetConveyor))
            return;

        var active = EnsureComp<ActiveVerticalConveyorCargoComponent>(cargoUid);
        active.SourceConveyor = ent.Owner;
        active.TargetConveyor = targetConveyor;
        active.VerticalOffset = ent.Comp.VerticalOffset;
        active.Elapsed = 0f;
        active.Duration = 1f / MathF.Max(0.25f, ent.Comp.LiftSpeed);
    }

    public override void Update(float frameTime)
    {
        base.Update(frameTime);

        if (_timing.ApplyingState || frameTime <= 0f)
            return;

        _finishedCargo.Clear();

        var query = EntityQueryEnumerator<ActiveVerticalConveyorCargoComponent, TransformComponent>();
        while (query.MoveNext(out var uid, out var active, out var xform))
        {
            if (TerminatingOrDeleted(uid) ||
                _containers.IsEntityInContainer(uid) ||
                !Exists(active.SourceConveyor) ||
                !Exists(active.TargetConveyor) ||
                !_vConveyorQuery.TryComp(active.SourceConveyor, out var srcComp) ||
                !CanLift((active.SourceConveyor, srcComp)))
            {
                _finishedCargo.Add(uid);
                continue;
            }

            // Keep cargo centered while elevating smoothly
            var srcXform = _xformQuery.GetComponent(active.SourceConveyor);
            var targetXform = _xformQuery.GetComponent(active.TargetConveyor);
            if (!srcXform.Anchored || !targetXform.Anchored)
            {
                _finishedCargo.Add(uid);
                continue;
            }

            active.Elapsed += frameTime;
            var progress = Math.Clamp(active.Elapsed / MathF.Max(0.05f, active.Duration), 0f, 1f);

            if (_zPhysQuery.TryComp(uid, out var zPhys))
            {
                zPhys.LocalPosition = active.VerticalOffset > 0 ? progress : (1f - progress);
                zPhys.Velocity = 0f;
                Dirty(uid, zPhys);
            }

            if (active.Elapsed < active.Duration)
                continue;

            if (_net.IsServer)
            {
                _transform.SetCoordinates(uid, xform, targetXform.Coordinates, xform.LocalRotation);
                if (_zPhysQuery.TryComp(uid, out var landedZ))
                {
                    landedZ.LocalPosition = 0f;
                    landedZ.Velocity = 0f;
                    landedZ.DecksFallen = 0;
                    Dirty(uid, landedZ);
                }

                if (_physQuery.TryComp(uid, out var phys))
                {
                    _physics.SetLinearVelocity(uid, Vector2.Zero, body: phys);
                    _physics.WakeBody(uid, body: phys);
                }

                EnsureComp<ConveyedComponent>(uid);
            }

            _finishedCargo.Add(uid);
        }

        for (var i = 0; i < _finishedCargo.Count; i++)
        {
            var uid = _finishedCargo[i];
            if (!TerminatingOrDeleted(uid))
                RemComp<ActiveVerticalConveyorCargoComponent>(uid);
        }

        _finishedCargo.Clear();
    }

    private bool CanLift(Entity<VerticalConveyorComponent> ent)
    {
        if (ent.Comp.VerticalOffset == 0)
            return false;

        if (!_xformQuery.TryComp(ent.Owner, out var xform) || !xform.Anchored)
            return false;

        if (_conveyorQuery.TryComp(ent.Owner, out var conv))
        {
            if (conv.State == ConveyorState.Off)
                return false;

            if (ent.Comp.RequirePower && !conv.Powered)
                return false;
        }

        return true;
    }

    private bool TryFindTargetConveyor(Entity<VerticalConveyorComponent> ent, out EntityUid targetConveyor)
    {
        targetConveyor = EntityUid.Invalid;
        if (!_xformQuery.TryComp(ent.Owner, out var xform) ||
            xform.GridUid is not { } gridUid ||
            !_gridQuery.TryComp(gridUid, out var grid))
        {
            return false;
        }

        var tile = _map.LocalToTile(gridUid, grid, xform.Coordinates);
        if (!_zLevels.TryResolveAlignedTile(gridUid, tile, ent.Comp.VerticalOffset, out var targetGridUid, out var targetGrid, out var targetTile))
            return false;

        foreach (var candidate in _map.GetAnchoredEntities(targetGridUid, targetGrid, targetTile))
        {
            if (candidate == ent.Owner || TerminatingOrDeleted(candidate))
                continue;

            if (_vConveyorQuery.HasComp(candidate) || _conveyorQuery.HasComp(candidate))
            {
                targetConveyor = candidate;
                return true;
            }
        }

        return false;
    }
}
