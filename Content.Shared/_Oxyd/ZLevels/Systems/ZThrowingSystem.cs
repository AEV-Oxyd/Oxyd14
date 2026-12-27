using System.Numerics;
using Content.Shared._Oxyd.ZLevels.Combat;
using Content.Shared._Oxyd.ZLevels.Components;
using Content.Shared.Throwing;
using Robust.Shared.Map;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Systems;
using Robust.Shared.Timing;

namespace Content.Shared._Oxyd.ZLevels.Systems;

/// <summary>
/// Gives thrown items/grenades on Z-maps a realistic upward vertical arc impulse so they clear
/// railings/tables and fall cleanly down open balconies and stairwells onto lower decks.
/// When an item is thrown directly at an open-space target (<see cref="ZThrowDropTargetComponent"/>),
/// arrests horizontal travel once the throw reaches open space and drives the item straight down
/// into the Z-level below.
/// </summary>
public sealed partial class ZThrowingSystem : EntitySystem
{
    [Dependency] private IGameTiming _timing = default!;
    [Dependency] private SharedPhysicsSystem _physics = default!;
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private SharedZLevelsSystem _zLevels = default!;
    [Dependency] private SharedZBallisticSystem _zBallistic = default!;
    [Dependency] private SharedZPhysicsSystem _zPhysics = default!;

    private EntityQuery<PhysicsComponent> _physQuery;
    private EntityQuery<ZPhysicsComponent> _zPhysQuery;
    private EntityQuery<ZThrowDropTargetComponent> _dropTargetQuery;
    private EntityQuery<TransformComponent> _xformQuery;

    public const float ThrowUpwardZVelocity = 1.5f;
    private const float OpenSpaceTargetMinZVel = 0.25f;
    private const float OpenSpaceTargetMaxZVel = 1.35f;
    private const float OpenSpaceDropArrestFactor = 0.05f;
    private const float OpenSpaceDropDownwardVel = -1.2f;
    private const float OpenSpaceDropMaxHeight = 0.05f;

    public override void Initialize()
    {
        base.Initialize();

        _physQuery = GetEntityQuery<PhysicsComponent>();
        _zPhysQuery = GetEntityQuery<ZPhysicsComponent>();
        _dropTargetQuery = GetEntityQuery<ZThrowDropTargetComponent>();
        _xformQuery = GetEntityQuery<TransformComponent>();
    }

    [SubscribeLocalEvent]
    private void OnThrown(ref ThrownEvent args)
    {
        if (_timing.ApplyingState)
            return;

        if (!_xformQuery.TryComp(args.Thrown, out var xform) ||
            xform.MapUid is not { } mapUid ||
            !_zLevels.TryGetZNetwork(mapUid, out _))
        {
            return;
        }

        var zPhys = EnsureComp<ZPhysicsComponent>(args.Thrown);
        if (zPhys.LocalPosition < 0.25f)
            zPhys.LocalPosition = 0.25f;

        if (_dropTargetQuery.TryComp(args.Thrown, out var dropTarget))
        {
            // Tailor the upward arc so the item clears obstacles on the way and arrives near
            // floor level right as it reaches the open-space target tile.
            var flyTime = Math.Clamp(dropTarget.ExpectedFlyTime, 0.05f, 1.5f);
            var arcVel = Math.Clamp(
                0.5f * SharedZPhysicsSystem.GravityAccelDecksPerSecSq * flyTime - 0.15f / flyTime,
                OpenSpaceTargetMinZVel,
                OpenSpaceTargetMaxZVel);
            _zPhysics.AddZVelocity(args.Thrown, arcVel, zPhys);
            return;
        }

        _zPhysics.AddZVelocity(args.Thrown, ThrowUpwardZVelocity, zPhys);
    }

    [SubscribeLocalEvent]
    private void OnThrowDoHit(Entity<ZThrowDropTargetComponent> ent, ref ThrowDoHitEvent args)
    {
        if (_timing.ApplyingState)
            return;

        // If the thrown item collided with a wall/target over solid ground before reaching
        // the open-space tile, cancel the open-space drop arrest so it bounces normally.
        if (_xformQuery.TryComp(ent.Owner, out var xform))
        {
            var worldPos = _transform.GetWorldPosition(xform);
            if (!_zBallistic.IsWorldPosOpenDownward(xform.MapID, worldPos))
                RemCompDeferred<ZThrowDropTargetComponent>(ent.Owner);
        }
    }

    [SubscribeLocalEvent]
    private void OnStopThrow(Entity<ZThrowDropTargetComponent> ent, ref StopThrowEvent args)
    {
        if (_timing.ApplyingState)
            return;

        if (!_xformQuery.TryComp(ent.Owner, out var xform) ||
            xform.MapUid is not { Valid: true } mapUid)
        {
            RemCompDeferred<ZThrowDropTargetComponent>(ent.Owner);
            return;
        }

        var curWorldPos = _transform.GetWorldPosition(xform);
        var hasMapBelow = _zLevels.TryGetMapOffset(mapUid, -1, out _);
        var currentlyOverOpenSpace = hasMapBelow && _zBallistic.IsWorldPosOpenDownward(xform.MapID, curWorldPos);

        if (currentlyOverOpenSpace)
        {
            if (_physQuery.TryComp(ent.Owner, out var body))
            {
                _physics.SetLinearVelocity(
                    ent.Owner,
                    body.LinearVelocity * OpenSpaceDropArrestFactor,
                    body: body);
            }

            var zPhys = _zPhysQuery.TryComp(ent.Owner, out var existingZ)
                ? existingZ
                : EnsureComp<ZPhysicsComponent>(ent.Owner);

            if (zPhys.LocalPosition > OpenSpaceDropMaxHeight)
                zPhys.LocalPosition = OpenSpaceDropMaxHeight;

            zPhys.Velocity = MathF.Min(zPhys.Velocity, OpenSpaceDropDownwardVel);
            EnsureComp<ActiveZPhysicsComponent>(ent.Owner);
            Dirty(ent.Owner, zPhys);
        }

        RemCompDeferred<ZThrowDropTargetComponent>(ent.Owner);
    }
}
