using System.Numerics;
using Content.Shared.ActionBlocker;
using Content.Shared.Hands.EntitySystems;
using Content.Shared.Interaction;
using Content.Shared.Interaction.Events;
using Content.Shared.Item;
using Content.Shared.Throwing;
using Robust.Shared.Containers;
using Robust.Shared.Network;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Components;
using Robust.Shared.Prototypes;
using Robust.Shared.Random;
using Robust.Shared.Timing;

namespace Content.Shared._Oxyd.Framework.Bundles;

/// <summary>
/// Manages deterministic predicted item bundles on top of <see cref="OxydPredContainerSystem"/>.
/// </summary>
public abstract partial class BundleSystem : EntitySystem
{
    [Dependency] private SharedHandsSystem _hands = default!;
    [Dependency] private IPrototypeManager _prototypes = default!;
    [Dependency] private INetManager _network = default!;
    [Dependency] protected IGameTiming timing = default!;
    [Dependency] private SharedInteractionSystem _interact = default!;
    [Dependency] protected SharedTransformSystem transform = default!;
    [Dependency] protected ThrowingSystem throwing = default!;
    [Dependency] protected OxydPredContainerSystem predcontainers = default!;
    [Dependency] private IRobustRandom _random = default!;
    [Dependency] private ActionBlockerSystem _actionBlocker = default!;
    [Dependency] private SharedContainerSystem _containers = default!;
    [Dependency] private SharedItemSystem _item = default!;

    public static readonly ProtoId<BundleGroup> bundleProto = "BaseBundle";
    public static readonly string storeKey = "storagebase";

    private bool _suppressEmptyBundleDelete;

    [SubscribeLocalEvent]
    private void OnInit(Entity<BundleComponent> ent, ref ComponentInit args)
    {
        predcontainers.EnsureContainer(ent, storeKey, null);
    }

    [SubscribeLocalEvent]
    public void OnRemove(EntityUid uid, BundleComponent comp, PredContRemoved args)
    {
        if (args.container.key != storeKey)
            return;
        if (!TryComp<BundableComponent>(args.uid, out var bundable))
            return;

        comp.usedVolume = Math.Max(0, comp.usedVolume - bundable.volume);
        afterRemove((uid, comp));
        // Always Dirty BundleComponent even when emptying into QueueDel so ResetPredictedEntities() rolls it back.
        Dirty(uid, comp);

        if (!_suppressEmptyBundleDelete &&
            !EntityManager.IsQueuedForDeletion(uid) &&
            predcontainers.GetContainer(uid, storeKey, out var cont) &&
            cont.contained.Count == 0)
        {
            QueueDel(uid);
        }
    }

    [SubscribeLocalEvent]
    public void OnInsert(EntityUid uid, BundleComponent comp, PredContInserted args)
    {
        if (args.container.key != storeKey)
            return;
        if (!TryComp<BundableComponent>(args.uid, out var bundable))
            return;

        comp.usedVolume += bundable.volume;
        afterMerge((uid, comp));
        Dirty(uid, comp);
    }

    [SubscribeLocalEvent]
    public void OnStateReset(EntityUid uid, BundleComponent comp, PredContStateReset args)
    {
        if (!args.resetted.TryGetValue(storeKey, out var cont))
            return;

        var total = 0;
        for (var i = 0; i < cont.contained.Count; i++)
        {
            if (TryComp<BundableComponent>(cont.contained[i], out var b))
                total += b.volume;
        }

        // Only overwrite authoritative usedVolume when every server-contained NetEntity is locally resolved;
        // otherwise keep the networked volume so unresolved/PVS-detached entries cannot cause an undercount.
        if (cont.contained.Count >= cont.serverNetContained.Count)
            comp.usedVolume = total;
        else
            comp.usedVolume = Math.Max(comp.usedVolume, total);

        afterStateReset((uid, comp));
    }

    [SubscribeLocalEvent]
    public void onHandInteract(Entity<BundleGenericInteractionComponent> ent, ref UseInHandEvent ev)
    {
        if (ev.Handled)
            return;
        if (TerminatingOrDeleted(ent.Owner) || EntityManager.IsQueuedForDeletion(ent.Owner))
            return;
        if (!predcontainers.GetContainer(ent.Owner, storeKey, out var cont))
            return;

        for (var i = 0; i < cont.contained.Count; i++)
        {
            var uid = cont.contained[i];
            if (TerminatingOrDeleted(uid) || EntityManager.IsQueuedForDeletion(uid))
                continue;
            if (_hands.TryPickupAnyHand(ev.User, uid))
            {
                ev.Handled = true;
                break;
            }
        }
    }

    [SubscribeLocalEvent]
    public void initRandom(Entity<BundleGenericInteractionComponent> ent, ref ComponentStartup ev)
    {
        if (_network.IsServer)
        {
            ent.Comp.throwRandom = _random.Next();
            Dirty(ent);
        }
    }

    [SubscribeLocalEvent]
    public void onThrowBundle(EntityUid ent, BundleGenericInteractionComponent comp, ThrownEvent ev)
    {
        if (TerminatingOrDeleted(ent) || EntityManager.IsQueuedForDeletion(ent))
            return;
        if (!TryComp<BundleComponent>(ent, out var bundle))
            return;
        if (!predcontainers.GetContainer(ent, storeKey, out var cont))
            return;

        var rand = new System.Random(comp.throwRandom);
        var maxAngle = Angle.FromDegrees(20);
        var pos = transform.GetWorldPosition(ent);
        var vel = TryComp<PhysicsComponent>(ev.Thrown, out var phys) ? phys.LinearVelocity : Vector2.Zero;
        var dir = vel.LengthSquared() > 1e-6f ? vel.Normalized() : Vector2.Zero;

        var snapshot = new List<EntityUid>(cont.contained);
        var prevSuppress = _suppressEmptyBundleDelete;
        _suppressEmptyBundleDelete = true;
        try
        {
            for (var i = 0; i < snapshot.Count; i++)
            {
                var resolve = snapshot[i];
                if (TerminatingOrDeleted(resolve) ||
                    EntityManager.IsQueuedForDeletion(resolve) ||
                    !TryComp<BundableComponent>(resolve, out var bundable))
                {
                    continue;
                }

                RemoveFromBundle((ent, bundle), (resolve, bundable), ev.User);
                transform.SetWorldPosition(resolve, pos);
                Vector2 impulse;
                if (dir.LengthSquared() > 1e-6f)
                {
                    var scatterAngle = new Angle((rand.NextSingle() * 2f - 1f) * maxAngle.Theta);
                    impulse = scatterAngle.RotateVec(dir);
                }
                else
                {
                    impulse = new Angle(rand.NextSingle() * MathF.Tau).ToVec();
                }

                throwing.TryThrow(resolve, impulse);
            }
        }
        finally
        {
            _suppressEmptyBundleDelete = prevSuppress;
        }

        QueueDel(ent);
    }

    [SubscribeLocalEvent]
    public void onUse(Entity<BundableComponent> ent, ref AfterInteractEvent ev)
    {
        if (ev.Handled || ev.Target is null || !ev.CanReach)
            return;

        var thing = ev.Target.Value;
        if (thing == ent.Owner)
            return;
        if (TerminatingOrDeleted(ent.Owner) || EntityManager.IsQueuedForDeletion(ent.Owner) ||
            TerminatingOrDeleted(thing) || EntityManager.IsQueuedForDeletion(thing))
        {
            return;
        }

        if (TryComp<BundleComponent>(thing, out var bundle))
        {
            if (_hands.IsHeld(thing, out var bundleHolder) && bundleHolder.Value != ev.User)
                return;
            if (!CanPlayerBundleItem(ev.User, ent.Owner))
                return;
            if (TryMerge(ent, (thing, bundle), ev.User))
                ev.Handled = true;
            return;
        }

        if (TryComp<BundableComponent>(thing, out var other))
        {
            if (ent.Comp.group != other.group)
                return;
            if (!CanPlayerBundleItem(ev.User, ent.Owner) || !CanPlayerBundleItem(ev.User, thing))
                return;
            if (!_prototypes.TryIndex<BundleGroup>(ent.Comp.group, out var proto) ||
                ent.Comp.volume + other.volume > proto.volume)
            {
                return;
            }

            // Spawning a new entity around existing networked items is server-authoritative.
            // Mark Handled on client so competing predicted AfterInteract handlers cannot mispredict.
            if (_network.IsClient)
            {
                ev.Handled = true;
                return;
            }

            var created = CreateBundle((thing, other), ev.User);
            if (created == EntityUid.Invalid)
                return;

            var createdComp = Comp<BundleComponent>(created);
            if (TryMerge(ent, (created, createdComp), ev.User))
            {
                ev.Handled = true;
                _hands.TryPickupAnyHand(ev.User, created);
            }
            else
            {
                RemoveFromBundle((created, createdComp), (thing, other), ev.User);
                if (!TerminatingOrDeleted(created) && !EntityManager.IsQueuedForDeletion(created))
                    QueueDel(created);
            }
        }
    }

    [SubscribeLocalEvent]
    public void onUseBundle(Entity<BundleGenericInteractionComponent> ent, ref AfterInteractEvent ev)
    {
        if (ev.Handled || !ev.CanReach || ev.Target is null)
            return;
        if (TerminatingOrDeleted(ent.Owner) || EntityManager.IsQueuedForDeletion(ent.Owner))
            return;
        if (!TryComp<BundleComponent>(ent, out var comp))
            return;

        var target = ev.Target.Value;
        if (target == ent.Owner)
            return;
        if (TerminatingOrDeleted(target) || EntityManager.IsQueuedForDeletion(target))
            return;

        if (TryComp<BundleComponent>(target, out var targbund))
        {
            if (_hands.IsHeld(target, out var targHolder) && targHolder.Value != ev.User)
                return;
            if (Transform(target).Anchored || !_actionBlocker.CanInteract(ev.User, target))
                return;
            if (!predcontainers.GetContainer(target, storeKey, out var targcont) ||
                !predcontainers.GetContainer(ent.Owner, storeKey, out var selfcont))
            {
                return;
            }

            var snapshot = new List<EntityUid>(targcont.contained);
            var prevSuppress = _suppressEmptyBundleDelete;
            _suppressEmptyBundleDelete = true;
            try
            {
                for (var i = 0; i < snapshot.Count; i++)
                {
                    var thing = snapshot[i];
                    if (TerminatingOrDeleted(thing) ||
                        EntityManager.IsQueuedForDeletion(thing) ||
                        !TryComp<BundableComponent>(thing, out var b))
                    {
                        continue;
                    }

                    if (!CanFit((thing, b), (ent, comp)))
                        break;

                    if (!predcontainers.TryTransferEntity(target, targcont, ent.Owner, selfcont, thing, ContainerOpMode.Predicted, actor: ev.User))
                        break;

                    ev.Handled = true;
                }
            }
            finally
            {
                _suppressEmptyBundleDelete = prevSuppress;
            }

            if (targcont.contained.Count == 0 && !TerminatingOrDeleted(target) && !EntityManager.IsQueuedForDeletion(target))
                QueueDel(target);
            return;
        }

        if (TryComp<BundableComponent>(target, out var targetBundable))
        {
            if (!CanPlayerBundleItem(ev.User, target))
                return;
            if (TryMerge((target, targetBundable), (ent, comp), ev.User))
                ev.Handled = true;
            return;
        }

        if (!predcontainers.GetContainer(ent.Owner, storeKey, out var cont))
            return;

        var proxySnapshot = new List<EntityUid>(cont.contained);
        HashSet<string>? failedPrototypes = null;
        for (var i = 0; i < proxySnapshot.Count; i++)
        {
            if (TerminatingOrDeleted(ent.Owner) || EntityManager.IsQueuedForDeletion(ent.Owner) ||
                TerminatingOrDeleted(target) || EntityManager.IsQueuedForDeletion(target))
            {
                break;
            }

            var thing = proxySnapshot[i];
            if (TerminatingOrDeleted(thing) || EntityManager.IsQueuedForDeletion(thing) || !cont.contained.Contains(thing))
                continue;

            var protoId = MetaData(thing).EntityPrototype?.ID;
            if (protoId != null && failedPrototypes != null && failedPrototypes.Contains(protoId))
                continue;

            if (_interact.InteractUsing(ev.User, thing, target, ev.ClickLocation, dropOverride: true, targetLimbs: ev.TargetLimbs))
            {
                ev.Handled = true;
                break;
            }

            if (protoId != null)
            {
                failedPrototypes ??= new HashSet<string>();
                failedPrototypes.Add(protoId);
            }
        }
    }

    public bool CanPlayerBundleItem(EntityUid user, EntityUid target)
    {
        if (TerminatingOrDeleted(user) || EntityManager.IsQueuedForDeletion(user))
            return false;
        if (TerminatingOrDeleted(target) || EntityManager.IsQueuedForDeletion(target))
            return false;
        if (Transform(target).Anchored)
            return false;
        if (TryComp<PhysicsComponent>(target, out var phys) && phys.BodyType == BodyType.Static)
            return false;

        if (_hands.IsHeld(target, out var holder))
            return holder.Value == user;

        if (_containers.IsEntityInContainer(target))
            return false;

        return _actionBlocker.CanPickup(user, target);
    }

    public bool CanFit(Entity<BundableComponent> ent, Entity<BundleComponent> bundle)
    {
        if (TerminatingOrDeleted(ent.Owner) || EntityManager.IsQueuedForDeletion(ent.Owner))
            return false;
        if (TerminatingOrDeleted(bundle.Owner) || EntityManager.IsQueuedForDeletion(bundle.Owner))
            return false;
        if (ent.Comp.group != bundle.Comp.group)
            return false;
        if (!_prototypes.TryIndex<BundleGroup>(bundle.Comp.group, out var proto))
            return false;
        return ent.Comp.volume + bundle.Comp.usedVolume <= proto.volume;
    }

    public bool TryMerge(Entity<BundableComponent> ent, Entity<BundleComponent> bundle, EntityUid? actor = null)
    {
        if (!CanFit(ent, bundle))
            return false;
        return predcontainers.TryInsertEntity(bundle, storeKey, ent.Owner, ContainerOpMode.Predicted, actor: actor);
    }

    public void RemoveFromBundle(Entity<BundleComponent> bundle, Entity<BundableComponent> ent, EntityUid? actor = null)
    {
        predcontainers.TryRemoveEntity(bundle, storeKey, ent.Owner, ContainerOpMode.Predicted, actor: actor);
    }

    public virtual void afterMerge(Entity<BundleComponent> bundle) { }

    public virtual void afterRemove(Entity<BundleComponent> bundle) { }

    public virtual void afterStateReset(Entity<BundleComponent> bundle) { }

    public EntityUid CreateBundle(Entity<BundableComponent> ent, EntityUid user)
    {
        if (TerminatingOrDeleted(ent.Owner) || EntityManager.IsQueuedForDeletion(ent.Owner))
            return EntityUid.Invalid;
        if (!_prototypes.TryIndex<BundleGroup>(ent.Comp.group, out var indexed))
            return EntityUid.Invalid;
        if (!_network.IsServer)
            return EntityUid.Invalid;

        var bundle = SpawnNextToOrDrop(bundleProto, user, null, indexed.components);
        var comp = EnsureComp<BundleComponent>(bundle);
        comp.group = ent.Comp.group;
        if (_prototypes.HasIndex(indexed.size))
            _item.SetSize(bundle, indexed.size);

        if (!TryMerge(ent, (bundle, comp), user))
        {
            QueueDel(bundle);
            return EntityUid.Invalid;
        }

        Dirty(bundle, comp);
        return bundle;
    }
}
