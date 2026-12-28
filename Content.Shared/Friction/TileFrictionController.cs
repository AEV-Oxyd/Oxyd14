using System.Numerics;
using Content.Shared.CCVar;
using Content.Shared.Gravity;
using Content.Shared.Interaction.Components;
using Content.Shared.Movement.Components;
using Content.Shared.Movement.Events;
using Content.Shared.Movement.Pulling.Components;
using Content.Shared.Movement.Systems;
using Content.Shared.Physics.Controllers;
using JetBrains.Annotations;
using Robust.Shared.Configuration;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Controllers;
using Robust.Shared.Utility;

namespace Content.Shared.Friction;

public sealed partial class TileFrictionController : VirtualController
{
    [Dependency] private IConfigurationManager _configManager = default!;
    [Dependency] private ITileDefinitionManager _tileDefinitionManager = default!;
    [Dependency] private SharedGravitySystem _gravity = default!;
    [Dependency] private SharedMapSystem _map = default!;
    [Dependency] private SharedMoverController _mover = default!;

    [Dependency] private EntityQuery<BlockMovementComponent> _blockMoverQuery = default!;
    [Dependency] private EntityQuery<CanMoveInAirComponent> _canMoveInAirQuery = default!;
    [Dependency] private EntityQuery<GravityComponent> _gravityQuery = default!;
    [Dependency] private EntityQuery<InputMoverComponent> _moverQuery = default!;
    [Dependency] private EntityQuery<MapComponent> _mapQuery = default!;
    [Dependency] private EntityQuery<MapGridComponent> _gridQuery = default!;
    [Dependency] private EntityQuery<MetaDataComponent> _metaQuery = default!;
    [Dependency] private EntityQuery<PullableComponent> _pullableQuery = default!;
    [Dependency] private EntityQuery<PullerComponent> _pullerQuery = default!;
    [Dependency] private EntityQuery<TileFrictionModifierComponent> _frictionQuery = default!;

    private const float PullChainFrictionModifier = 0.2f;

    private float _frictionModifier;
    private float _minDamping;
    private float _airDamping;
    private float _offGridDamping;

    public override void Initialize()
    {
        UpdatesAfter.Add(typeof(SharedMoverController));
        UpdatesAfter.Add(typeof(SharedConveyorController));
        base.Initialize();

        Subs.CVar(_configManager, CCVars.TileFrictionModifier, value => _frictionModifier = value, true);
        Subs.CVar(_configManager, CCVars.MinFriction, value => _minDamping = value, true);
        Subs.CVar(_configManager, CCVars.AirFriction, value => _airDamping = value, true);
        Subs.CVar(_configManager, CCVars.OffgridFriction, value => _offGridDamping = value, true);
    }

    public override void UpdateBeforeSolve(bool prediction, float frameTime)
    {
        base.UpdateBeforeSolve(prediction, frameTime);

        foreach (var ent in PhysicsSystem.AwakeBodies)
        {
            var uid = ent.Owner;
            var body = ent.Comp1;

            if (prediction && !body.Predict)
                continue;

            if (!body.CanCollide || body.BodyType == BodyType.Static)
                continue;

            if (_metaQuery.TryComp(uid, out var meta) && meta.EntityPaused && !body.IgnorePaused)
                continue;

            // Only apply friction when it's not a mob currently using mob movement.
            if (_mover.UseMobMovement(uid))
                continue;

            var xform = ent.Comp2;

            switch (body.BodyType)
            {
                case BodyType.Dynamic:
                {
                    // Extra catch for input movers that may be temporarily unable to move for whatever reason.
                    // Block movement shouldn't be added and removed frivolously so it should be reliable to use this
                    // as a check for brains and such which have input mover purely for ghosting behavior.
                    DebugTools.Assert(!_moverQuery.HasComp(uid) || _blockMoverQuery.HasComp(uid),
                        $"Input mover: {ToPrettyString(uid)} in TileFrictionController is not the correct BodyType, BodyType found: {body.BodyType}, expected: KinematicController or Kinematic.");

                    // Skip bodies at complete rest with no pending forces/torques; the island solver only damps
                    // velocity after integrating force/torque and before solving contacts/joints.
                    if (body.LinearVelocity == Vector2.Zero &&
                        body.AngularVelocity == 0f &&
                        body.Force == Vector2.Zero &&
                        body.Torque == 0f)
                        continue;

                    var friction = GetFriction(uid, body, xform);
                    PhysicsSystem.SetLinearDamping(uid, body, friction);
                    PhysicsSystem.SetAngularDamping(uid, body, friction);
                    break;
                }

                // Kinematic just for aghost.
                case BodyType.KinematicController:
                case BodyType.Kinematic when _moverQuery.HasComp(uid):
                {
                    if (body.LinearVelocity == Vector2.Zero && body.AngularVelocity == 0f)
                        continue;

                    // Physics engine doesn't apply damping to Kinematic/KinematicController bodies, so apply the
                    // exact same damping equation here via predicted setters (never mutate velocity fields directly).
                    var friction = GetFriction(uid, body, xform);
                    var damping = Math.Clamp(1.0f - frameTime * friction, 0.0f, 1.0f);

                    if (body.LinearVelocity != Vector2.Zero)
                        PhysicsSystem.SetLinearVelocity(uid, body.LinearVelocity * damping, wakeBody: false, body: body);

                    if (body.AngularVelocity != 0f)
                        PhysicsSystem.SetAngularVelocity(uid, body.AngularVelocity * damping, body: body);

                    break;
                }
            }
        }
    }

    /// <summary>
    /// Computes the effective friction/damping value for an entity given its current physics state and tile.
    /// Deterministic across client and server so predicted physics ticks match server simulation.
    /// </summary>
    [Pure]
    public float GetFriction(EntityUid uid, PhysicsComponent body, TransformComponent xform)
    {
        var hasGrid = _gridQuery.TryComp(xform.GridUid, out var grid);
        float friction;

        // If we're not touching the ground, don't use tile friction.
        if (body.BodyStatus != BodyStatus.OnGround && !_canMoveInAirQuery.HasComp(uid) ||
            _gravity.IsWeightless(uid) ||
            !xform.Coordinates.IsValid(EntityManager))
        {
            friction = hasGrid ? _airDamping : _offGridDamping;
        }
        else
        {
            friction = _frictionModifier * GetTileFriction(xform, grid);
        }

        var bodyModifier = _frictionQuery.TryComp(uid, out var frictionComp)
            ? frictionComp.Modifier
            : 1f;

        var ev = new TileFrictionEvent(bodyModifier);
        RaiseLocalEvent(uid, ref ev);
        bodyModifier = ev.Modifier;

        // If we're sandwiched between 2 pullers reduce friction.
        if (_pullerQuery.TryComp(uid, out var puller) && puller.Pulling != null &&
            _pullableQuery.TryComp(uid, out var pullable) && pullable.BeingPulled)
        {
            bodyModifier *= PullChainFrictionModifier;
        }

        return MathF.Max(_minDamping, friction * bodyModifier);
    }

    [Pure]
    private float GetTileFriction(TransformComponent xform, MapGridComponent? grid)
    {
        var tileModifier = 1f;

        // If not on a grid and not in the air then return the map's friction.
        if (grid == null || xform.GridUid is not { } gridUid)
        {
            return _frictionQuery.TryComp(xform.MapUid, out var mapFriction)
                ? mapFriction.Modifier
                : tileModifier;
        }

        if (!_map.TryGetTileRef(gridUid, grid, xform.Coordinates, out var tile))
        {
            return _frictionQuery.TryComp(xform.MapUid, out var mapFriction)
                ? mapFriction.Modifier
                : tileModifier;
        }

        // If it's a map but on an empty tile then just assume it has gravity.
        if (tile.Tile.IsEmpty &&
            _mapQuery.HasComp(gridUid) &&
            (!_gravityQuery.TryComp(gridUid, out var gravity) || gravity.Enabled))
        {
            return tileModifier;
        }

        // Check for anchored ents that modify friction.
        var anchored = _map.GetAnchoredEntities(gridUid, grid, tile.GridIndices);
        while (anchored.MoveNext(out var tileEnt))
        {
            if (_frictionQuery.TryComp(tileEnt, out var friction))
                tileModifier *= friction.Modifier;
        }

        var tileDef = _tileDefinitionManager[tile.Tile.TypeId];
        return tileDef.Friction * tileModifier;
    }

    public void SetModifier(EntityUid entityUid, float value, TileFrictionModifierComponent? friction = null)
    {
        if (!_frictionQuery.Resolve(entityUid, ref friction) || value.Equals(friction.Modifier))
            return;

        friction.Modifier = value;
        Dirty(entityUid, friction);
    }
}
