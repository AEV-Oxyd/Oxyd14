using System.Numerics;
using Content.Server.Stack;
using Content.Server.Stunnable;
using Content.Shared._Oxyd.ZLevels.Combat;
using Content.Shared._Oxyd.ZLevels.Components;
using Content.Shared._Oxyd.ZLevels.Ladders;
using Content.Shared._Oxyd.ZLevels.Systems;
using Content.Shared.ActionBlocker;
using Content.Shared.CombatMode;
using Content.Shared.Damage.Systems;
using Content.Shared.Explosion;
using Content.Shared.Hands.Components;
using Content.Shared.Hands.EntitySystems;
using Content.Shared.Input;
using Content.Shared.Movement.Pulling.Components;
using Content.Shared.Movement.Pulling.Systems;
using Content.Shared.Stacks;
using Content.Shared.Standing;
using Content.Shared.Throwing;
using Robust.Shared.GameStates;
using Robust.Shared.Input.Binding;
using Robust.Shared.Map;
using Robust.Shared.Physics.Components;
using Robust.Shared.Player;
using Robust.Shared.Random;
using Robust.Shared.Timing;

namespace Content.Server.Hands.Systems
{
    public sealed partial class HandsSystem : SharedHandsSystem
    {
        [Dependency] private IGameTiming _timing = default!;
        [Dependency] private IRobustRandom _random = default!;
        [Dependency] private StackSystem _stackSystem = default!;
        [Dependency] private ActionBlockerSystem _actionBlockerSystem = default!;
        [Dependency] private SharedTransformSystem _transformSystem = default!;
        [Dependency] private PullingSystem _pullingSystem = default!;
        [Dependency] private ThrowingSystem _throwingSystem = default!;
        [Dependency] private SharedMapSystem _map = default!;
        [Dependency] private SharedZLevelsSystem _zLevels = default!;
        [Dependency] private SharedZBallisticSystem _zBallistic = default!;
        [Dependency] private SharedZLadderSystem _zLadders = default!;
        [Dependency] private EntityQuery<PhysicsComponent> _physicsQuery = default!;

        /// <summary>
        /// Items dropped when the holder falls down will be launched in
        /// a direction offset by up to this many degrees from the holder's
        /// movement direction.
        /// </summary>
        private const float DropHeldItemsSpread = 45;

        public override void Initialize()
        {
            base.Initialize();

            SubscribeLocalEvent<HandsComponent, DisarmedEvent>(OnDisarmed, before: new[] {typeof(StunSystem), typeof(SharedStaminaSystem)});

            SubscribeLocalEvent<HandsComponent, ComponentGetState>(GetComponentState);

            SubscribeLocalEvent<HandsComponent, BeforeExplodeEvent>(OnExploded);

            SubscribeLocalEvent<HandsComponent, DropHandItemsEvent>(OnDropHandItems);

            CommandBinds.Builder
                .Bind(ContentKeyFunctions.ThrowItemInHand, new PointerInputCmdHandler(HandleThrowItem))
                .Register<HandsSystem>();
        }

        public override void Shutdown()
        {
            base.Shutdown();

            CommandBinds.Unregister<HandsSystem>();
        }

        private void GetComponentState(EntityUid uid, HandsComponent hands, ref ComponentGetState args)
        {
            // If we only switch hands don't send a full state.
            if (args.FromTick > hands.CreationTick && hands.LastUnclassifiedDirty >= args.FromTick)
            {
                var aspects = EntityManager.GetModifiedAspects(hands, args.FromTick);

                if (aspects == ActiveHandIdIndex)
                {
                    args.State = new HandsComponentActiveHandDeltaState(hands.ActiveHandId);
                    return;
                }
            }

            // Get full state.
            args.State = new HandsComponentState(
                hands.ActiveHandId,
                hands.Hands,
                hands.SortedHands,
                hands.ShowInHands,
                hands.HandDisplacement,
                hands.LeftHandDisplacement,
                hands.RightHandDisplacement,
                hands.CanBeStripped);
        }


        private void OnExploded(Entity<HandsComponent> ent, ref BeforeExplodeEvent args)
        {
            if (ent.Comp.DisableExplosionRecursion)
                return;

            foreach (var held in EnumerateHeld(ent.AsNullable()))
            {
                args.Contents.Add(held);
            }
        }

        private void OnDisarmed(EntityUid uid, HandsComponent component, ref DisarmedEvent args)
        {
            if (args.Handled)
                return;

            // Break any pulls
            if (TryComp(uid, out PullerComponent? puller) && TryComp(puller.Pulling, out PullableComponent? pullable))
                _pullingSystem.TryStopPull(puller.Pulling.Value, pullable);

            var offsetRandomCoordinates = _transformSystem.GetMoverCoordinates(args.Target).Offset(_random.NextVector2(1f, 1.5f));
            if (!ThrowHeldItem(args.Target, offsetRandomCoordinates))
                return;

            args.PopupPrefix = "disarm-action-";

            args.Handled = true; // no shove/stun.
        }

        #region interactions

        private bool HandleThrowItem(ICommonSession? playerSession, EntityCoordinates coordinates, EntityUid entity)
        {
            if (playerSession?.AttachedEntity is not {Valid: true} player || !Exists(player) || !coordinates.IsValid(EntityManager))
                return false;

            return ThrowHeldItem(player, coordinates);
        }

        /// <summary>
        /// Throw the player's currently held item.
        /// </summary>
        public bool ThrowHeldItem(EntityUid player, EntityCoordinates coordinates, float minDistance = 0.1f)
        {
            if (ContainerSystem.IsEntityInContainer(player) ||
                !TryComp(player, out HandsComponent? hands) ||
                !TryGetActiveItem((player, hands), out var throwEnt) ||
                !_actionBlockerSystem.CanThrow(player, throwEnt.Value))
                return false;

            if (_timing.CurTime < hands.NextThrowTime)
                return false;
            hands.NextThrowTime = _timing.CurTime + hands.ThrowCooldown;

            if (TryComp(throwEnt, out StackComponent? stack) && stack.Count > 1 && stack.ThrowIndividually)
            {
                var splitStack = _stackSystem.Split((throwEnt.Value, stack), 1, Comp<TransformComponent>(player).Coordinates);

                if (splitStack is not {Valid: true})
                    return false;

                throwEnt = splitStack.Value;
            }

            var playerMapCoords = _transformSystem.GetMapCoordinates(player);
            var targetMapCoords = _transformSystem.ToMapCoordinates(coordinates);

            // Multi-Z ladder cross-deck throwing: when sitting at a linked ladder and clicking
            // inside the 3-tile ladder preview on the adjacent deck, launch the item from the
            // paired ladder on that deck toward the clicked tile.
            var isLadderCrossZThrow = false;
            var launchOrigin = playerMapCoords;
            if (targetMapCoords.MapId != playerMapCoords.MapId &&
                _zLadders.TryGetLadderCrossZOrigin(player, targetMapCoords, out var ladderOrigin, out _))
            {
                isLadderCrossZThrow = true;
                launchOrigin = ladderOrigin;
            }

            var direction = targetMapCoords.Position - launchOrigin.Position;
            if (direction == Vector2.Zero)
                return true;

            var length = direction.Length();
            var distance = Math.Clamp(length, minDistance, hands.ThrowRange);
            direction *= distance / length;

            var throwSpeed = hands.BaseThrowspeed;

            // Let other systems change the thrown entity (useful for virtual items)
            // or the throw strength.
            var ev = new BeforeThrowEvent(throwEnt.Value, direction, throwSpeed, player);
            RaiseLocalEvent(player, ref ev);

            if (ev.Cancelled)
                return true;

            // This can grief the above event so we raise it afterwards
            if (IsHolding((player, hands), throwEnt, out _) && !TryDrop(player, throwEnt.Value))
                return false;

            if (isLadderCrossZThrow)
            {
                if (_map.TryFindGridAt(launchOrigin, out var targetGridUid, out _))
                    _transformSystem.SetCoordinates(ev.ItemUid, _transformSystem.ToCoordinates(targetGridUid, launchOrigin));
                else
                    _transformSystem.SetMapCoordinates(ev.ItemUid, launchOrigin);
            }

            // Multi-Z open-space target detection: if the clamped throw destination is over open
            // space above a lower Z-level (or the player explicitly targeted a lower deck beneath
            // open space), end the throw there without sliding and drop the item straight below.
            var clampedTargetWorldPos = launchOrigin.Position + ev.Direction;
            var targetsLowerOpenSpace = false;
            if (launchOrigin.MapId != MapId.Nullspace &&
                _zLevels.TryGetZMap(launchOrigin.MapId, out var launchZMap) &&
                _zLevels.TryGetMapOffset(launchZMap.Owner, -1, out _))
            {
                var sameMapOrLower = targetMapCoords.MapId == launchOrigin.MapId ||
                                     (_zLevels.IsSameZNetwork(launchOrigin.MapId, targetMapCoords.MapId, out var dSrc, out var dDst) &&
                                      dDst < dSrc);
                if (sameMapOrLower && _zBallistic.IsWorldPosOpenDownward(launchOrigin.MapId, clampedTargetWorldPos))
                {
                    targetsLowerOpenSpace = true;
                    var dropTarget = EnsureComp<ZThrowDropTargetComponent>(ev.ItemUid);
                    dropTarget.SourceMapId = launchOrigin.MapId;
                    dropTarget.TargetWorldPos = clampedTargetWorldPos;
                    dropTarget.ExpectedFlyTime = ev.Direction.Length() / MathF.Max(ev.ThrowSpeed, 0.1f);
                    Dirty(ev.ItemUid, dropTarget);
                }
            }

            var compensateFriction = !targetsLowerOpenSpace && !HasComp<LandAtCursorComponent>(ev.ItemUid);
            var pushbackRatio = isLadderCrossZThrow ? 0f : ThrowingSystem.PushbackDefault;
            _throwingSystem.TryThrow(ev.ItemUid, ev.Direction, ev.ThrowSpeed, ev.PlayerUid, pushbackRatio: pushbackRatio, compensateFriction: compensateFriction);

            return true;
        }

        private void OnDropHandItems(Entity<HandsComponent> entity, ref DropHandItemsEvent args)
        {
            // If the holder doesn't have a physics component, they ain't moving
            var holderVelocity = _physicsQuery.TryComp(entity, out var physics) ? physics.LinearVelocity : Vector2.Zero;
            var spreadMaxAngle = Angle.FromDegrees(DropHeldItemsSpread);

            foreach (var hand in entity.Comp.Hands.Keys)
            {
                if (!TryGetHeldItem(entity.AsNullable(), hand, out var heldEntity))
                    continue;

                var throwAttempt = new FellDownThrowAttemptEvent(entity);
                RaiseLocalEvent(heldEntity.Value, ref throwAttempt);

                if (throwAttempt.Cancelled)
                    continue;

                if (!TryDrop(entity.AsNullable(), hand, checkActionBlocker: false))
                    continue;

                // Rotate the item's throw vector a bit for each item
                var angleOffset = _random.NextAngle(-spreadMaxAngle, spreadMaxAngle);
                // Rotate the holder's velocity vector by the angle offset to get the item's velocity vector
                var itemVelocity = angleOffset.RotateVec(holderVelocity);
                // Decrease the distance of the throw by a random amount
                itemVelocity *= _random.NextFloat(1f);
                // Heavier objects don't get thrown as far
                // If the item doesn't have a physics component, it isn't going to get thrown anyway, but we'll assume infinite mass
                itemVelocity *= _physicsQuery.TryComp(heldEntity, out var heldPhysics) ? heldPhysics.InvMass : 0;
                // Throw at half the holder's intentional throw speed and
                // vary the speed a little to make it look more interesting
                var throwSpeed = entity.Comp.BaseThrowspeed * _random.NextFloat(0.45f, 0.55f);

                _throwingSystem.TryThrow(heldEntity.Value,
                    itemVelocity,
                    throwSpeed,
                    entity,
                    pushbackRatio: 0,
                    compensateFriction: false
                );
            }
        }

        #endregion
    }
}
