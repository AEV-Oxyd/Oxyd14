using System.Numerics;
using Content.Shared._Oxyd.ZLevels.Components;
using Content.Shared._Oxyd.ZLevels.Events;
using Content.Shared._Oxyd.ZLevels.Systems;
using Content.Shared.Examine;
using Content.Shared.Ghost.Components;
using Content.Shared.Interaction;
using Content.Shared.Popups;
using Content.Shared.Verbs;
using Robust.Shared.Audio;
using Robust.Shared.Audio.Systems;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Network;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Systems;

namespace Content.Shared._Oxyd.ZLevels.Ladders;

/// <summary>
/// Auto-links aligned <see cref="ZLadderComponent"/> entities across adjacent decks of a
/// <see cref="MultiZGridComponent"/> and handles climbing up and down via interaction and verbs.
/// </summary>
public sealed partial class SharedZLadderSystem : EntitySystem
{
    [Dependency] private INetManager _net = default!;
    [Dependency] private SharedMapSystem _map = default!;
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private SharedPhysicsSystem _physics = default!;
    [Dependency] private SharedAudioSystem _audio = default!;
    [Dependency] private SharedPopupSystem _popup = default!;
    [Dependency] private SharedZLevelsSystem _zLevels = default!;

    private EntityQuery<ZLadderComponent> _ladderQuery;
    private EntityQuery<ZPhysicsComponent> _zPhysQuery;
    private EntityQuery<PhysicsComponent> _physQuery;
    private EntityQuery<MapGridComponent> _gridQuery;
    private EntityQuery<TransformComponent> _xformQuery;
    private EntityQuery<GhostComponent> _ghostQuery;

    public override void Initialize()
    {
        base.Initialize();

        _ladderQuery = GetEntityQuery<ZLadderComponent>();
        _zPhysQuery = GetEntityQuery<ZPhysicsComponent>();
        _physQuery = GetEntityQuery<PhysicsComponent>();
        _gridQuery = GetEntityQuery<MapGridComponent>();
        _xformQuery = GetEntityQuery<TransformComponent>();
        _ghostQuery = GetEntityQuery<GhostComponent>();
    }

    [SubscribeLocalEvent]
    private void OnLadderStartup(Entity<ZLadderComponent> ent, ref ComponentStartup args)
    {
        TryAutoLink(ent);
    }

    [SubscribeLocalEvent]
    private void OnLadderShutdown(Entity<ZLadderComponent> ent, ref ComponentShutdown args)
    {
        UnlinkAll(ent);
    }

    [SubscribeLocalEvent]
    private void OnLadderAnchorChanged(Entity<ZLadderComponent> ent, ref AnchorStateChangedEvent args)
    {
        if (args.Anchored)
            TryAutoLink(ent);
        else
            UnlinkAll(ent);
    }

    [SubscribeLocalEvent]
    private void OnMultiZDeckChanged(ref MultiZGridDeckChangedEvent args)
    {
        var query = EntityQueryEnumerator<ZLadderComponent, TransformComponent>();
        while (query.MoveNext(out var uid, out var ladder, out var xform))
        {
            if (xform.GridUid == args.DeckGridUid && xform.Anchored)
                TryAutoLink((uid, ladder));
        }
    }

    [SubscribeLocalEvent]
    private void OnActivate(Entity<ZLadderComponent> ent, ref ActivateInWorldEvent args)
    {
        if (args.Handled)
            return;

        // Default activation prefers climbing up when both directions exist, otherwise whichever direction is linked.
        if (CanClimb(ent.Comp, +1))
        {
            args.Handled = TryClimb(args.User, ent, +1);
            return;
        }

        if (CanClimb(ent.Comp, -1))
        {
            args.Handled = TryClimb(args.User, ent, -1);
        }
    }

    [SubscribeLocalEvent]
    private void OnGetInteractionVerbs(Entity<ZLadderComponent> ent, ref GetVerbsEvent<InteractionVerb> args)
    {
        var isGhost = _ghostQuery.HasComp(args.User);
        if (!isGhost && (!args.CanAccess || !args.CanInteract))
            return;

        var user = args.User;

        if (CanClimb(ent.Comp, +1))
        {
            args.Verbs.Add(new InteractionVerb
            {
                Text = "Climb Up",
                Priority = 2,
                Act = () => TryClimb(user, ent, +1),
            });
        }

        if (CanClimb(ent.Comp, -1))
        {
            args.Verbs.Add(new InteractionVerb
            {
                Text = "Climb Down",
                Priority = 1,
                Act = () => TryClimb(user, ent, -1),
            });
        }
    }

    [SubscribeLocalEvent]
    private void OnGetAlternativeVerbs(Entity<ZLadderComponent> ent, ref GetVerbsEvent<AlternativeVerb> args)
    {
        var isGhost = _ghostQuery.HasComp(args.User);
        if (!isGhost && (!args.CanAccess || !args.CanInteract))
            return;

        var user = args.User;

        // Alt-click provides instant Climb Down when both up and down exist (or Climb Up if only up exists).
        if (CanClimb(ent.Comp, -1))
        {
            args.Verbs.Add(new AlternativeVerb
            {
                Text = "Climb Down",
                Priority = 2,
                Act = () => TryClimb(user, ent, -1),
            });
        }
        else if (CanClimb(ent.Comp, +1))
        {
            args.Verbs.Add(new AlternativeVerb
            {
                Text = "Climb Up",
                Priority = 1,
                Act = () => TryClimb(user, ent, +1),
            });
        }
    }

    [SubscribeLocalEvent]
    private void OnExamined(Entity<ZLadderComponent> ent, ref ExaminedEvent args)
    {
        var up = CanClimb(ent.Comp, +1);
        var down = CanClimb(ent.Comp, -1);

        if (up && down)
            args.PushText("Connects both the deck above and the deck below. Activate to climb up, Alt-click or use verbs to climb down.");
        else if (up)
            args.PushText("Leads up to the deck above.");
        else if (down)
            args.PushText("Leads down to the deck below.");
        else
            args.PushText("Not connected to any adjacent deck.");
    }

    /// <summary>
    /// Attempts to link <paramref name="ent"/> with aligned ladders on <c>z + 1</c> and <c>z - 1</c>.
    /// </summary>
    public void TryAutoLink(Entity<ZLadderComponent> ent)
    {
        if (TerminatingOrDeleted(ent.Owner) || !_xformQuery.TryComp(ent.Owner, out var xform) || !xform.Anchored)
            return;

        if (xform.GridUid is not { } gridUid || !_gridQuery.TryComp(gridUid, out var grid))
            return;

        var tile = _map.LocalToTile(gridUid, grid, xform.Coordinates);
        TryLinkDirection(ent, gridUid, tile, +1);
        TryLinkDirection(ent, gridUid, tile, -1);
    }

    /// <summary>
    /// Moves <paramref name="user"/> vertically along <paramref name="ladder"/> by <paramref name="deltaZ"/> (<c>+1</c> or <c>-1</c>),
    /// firing <see cref="ZLevelBeforeMapMoveEvent"/> and <see cref="ZLevelAfterMapMoveEvent"/> so cross-Z pulling stays intact.
    /// </summary>
    public bool TryClimb(EntityUid user, Entity<ZLadderComponent> ladder, int deltaZ)
    {
        if (deltaZ != 1 && deltaZ != -1)
            return false;

        if (!CanClimb(ladder.Comp, deltaZ))
            return false;

        var targetLadderUid = deltaZ > 0 ? ladder.Comp.LinkedUp!.Value : ladder.Comp.LinkedDown!.Value;
        if (TerminatingOrDeleted(targetLadderUid))
            return false;

        if (!_xformQuery.TryComp(user, out var userXform) ||
            !_xformQuery.TryComp(ladder.Owner, out var srcXform) ||
            !_xformQuery.TryComp(targetLadderUid, out var dstXform))
        {
            return false;
        }

        if (srcXform.MapUid is not { } oldMapUid || dstXform.MapUid is not { } newMapUid)
            return false;

        var oldDepth = _zLevels.GetDepth(oldMapUid);
        var newDepth = _zLevels.GetDepth(newMapUid);

        if (_net.IsServer)
        {
            var beforeEv = new ZLevelBeforeMapMoveEvent(oldMapUid, newMapUid, oldDepth, newDepth);
            RaiseLocalEvent(user, ref beforeEv);
            if (beforeEv.Cancelled)
                return false;

            if (dstXform.GridUid is { } dstGrid && dstXform.ParentUid == dstGrid)
            {
                _transform.SetCoordinates(user, userXform, new EntityCoordinates(dstGrid, dstXform.LocalPosition), userXform.LocalRotation);
            }
            else
            {
                var worldPos = _transform.GetWorldPosition(dstXform);
                _transform.SetMapCoordinates(user, new MapCoordinates(worldPos, dstXform.MapID));
            }

            if (_physQuery.TryComp(user, out var body))
                _physics.SetLinearVelocity(user, Vector2.Zero, body: body);

            if (_zPhysQuery.TryComp(user, out var zPhys))
            {
                zPhys.LocalPosition = 0f;
                zPhys.Velocity = 0f;
                zPhys.DecksFallen = 0;
                zPhys.DescendingStair = false;
                zPhys.LastGridUid = dstXform.GridUid;
                if (dstXform.GridUid is { } gUid && _gridQuery.TryComp(gUid, out var grid))
                    zPhys.LastTileIndices = _map.LocalToTile(gUid, grid, userXform.Coordinates);
                Dirty(user, zPhys);
            }

            var afterEv = new ZLevelAfterMapMoveEvent(oldMapUid, newMapUid, oldDepth, newDepth);
            RaiseLocalEvent(user, ref afterEv);
        }

        if (ladder.Comp.ClimbSound != null)
            _audio.PlayPredicted(ladder.Comp.ClimbSound, targetLadderUid, user, AudioParams.Default.WithVariation(0.15f));

        _popup.PopupPredicted(deltaZ > 0 ? "You climb up the ladder." : "You climb down the ladder.", user, user);
        return true;
    }

    public bool CanClimb(ZLadderComponent comp, int deltaZ)
    {
        if (deltaZ > 0)
            return comp.CanClimbUp && comp.LinkedUp is { } up && !TerminatingOrDeleted(up);

        if (deltaZ < 0)
            return comp.CanClimbDown && comp.LinkedDown is { } down && !TerminatingOrDeleted(down);

        return false;
    }

    private void TryLinkDirection(Entity<ZLadderComponent> ent, EntityUid gridUid, Vector2i tile, int deltaZ)
    {
        if (!_zLevels.TryResolveAlignedTile(gridUid, tile, deltaZ, out var targetGridUid, out var targetGrid, out var targetTile))
            return;

        foreach (var candidate in _map.GetAnchoredEntities(targetGridUid, targetGrid, targetTile))
        {
            if (candidate == ent.Owner || TerminatingOrDeleted(candidate))
                continue;

            if (!_ladderQuery.TryComp(candidate, out var other))
                continue;

            if (deltaZ > 0)
            {
                if (ent.Comp.LinkedUp == candidate && other.LinkedDown == ent.Owner)
                    return;

                UnlinkPair(ent.Owner, ent.Comp, isUpperDirection: true);
                UnlinkPair(candidate, other, isUpperDirection: false);

                ent.Comp.LinkedUp = candidate;
                other.LinkedDown = ent.Owner;
                Dirty(ent);
                Dirty(candidate, other);

                var ev = new ZLadderLinkChangedEvent(ent.Owner, candidate, Linked: true);
                RaiseLocalEvent(ref ev);
            }
            else
            {
                if (ent.Comp.LinkedDown == candidate && other.LinkedUp == ent.Owner)
                    return;

                UnlinkPair(ent.Owner, ent.Comp, isUpperDirection: false);
                UnlinkPair(candidate, other, isUpperDirection: true);

                ent.Comp.LinkedDown = candidate;
                other.LinkedUp = ent.Owner;
                Dirty(ent);
                Dirty(candidate, other);

                var ev = new ZLadderLinkChangedEvent(candidate, ent.Owner, Linked: true);
                RaiseLocalEvent(ref ev);
            }

            return;
        }
    }

    private void UnlinkAll(Entity<ZLadderComponent> ent)
    {
        UnlinkPair(ent.Owner, ent.Comp, isUpperDirection: true);
        UnlinkPair(ent.Owner, ent.Comp, isUpperDirection: false);
    }

    private void UnlinkPair(EntityUid uid, ZLadderComponent comp, bool isUpperDirection)
    {
        var partner = isUpperDirection ? comp.LinkedUp : comp.LinkedDown;
        if (partner == null)
            return;

        var lower = isUpperDirection ? uid : partner.Value;
        var upper = isUpperDirection ? partner.Value : uid;

        if (isUpperDirection)
            comp.LinkedUp = null;
        else
            comp.LinkedDown = null;

        if (!TerminatingOrDeleted(uid))
            Dirty(uid, comp);

        if (!TerminatingOrDeleted(partner.Value) && _ladderQuery.TryComp(partner.Value, out var partnerComp))
        {
            if (isUpperDirection)
                partnerComp.LinkedDown = null;
            else
                partnerComp.LinkedUp = null;

            Dirty(partner.Value, partnerComp);
        }

        var ev = new ZLadderLinkChangedEvent(lower, upper, Linked: false);
        RaiseLocalEvent(ref ev);
    }
}
