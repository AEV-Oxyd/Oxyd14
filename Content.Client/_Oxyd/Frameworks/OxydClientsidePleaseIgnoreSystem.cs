using Content.Shared._Oxyd.Framework;
using Robust.Client.GameObjects;
using Robust.Client.Player;

namespace Content.Client._Oxyd.Framework;

/// <summary>
/// Hides and suppresses local collisions for server-authoritative entities marked to be ignored
/// by a specific actor (broadcast-and-filter using a single 4-byte NetEntity).
/// </summary>
public sealed partial class OxydClientsidePleaseIgnoreSystem : EntitySystem
{
    [Dependency] private IPlayerManager _playerManager = default!;
    [Dependency] private SpriteSystem _sprite = default!;

    private EntityQuery<ClientsidePleaseIgnoreComponent> _ignoreQuery;
    private EntityQuery<SpriteComponent> _spriteQuery;

    public override void Initialize()
    {
        base.Initialize();
        _ignoreQuery = GetEntityQuery<ClientsidePleaseIgnoreComponent>();
        _spriteQuery = GetEntityQuery<SpriteComponent>();
    }

    [SubscribeLocalEvent]
    private void OnIgnoreStartup(Entity<ClientsidePleaseIgnoreComponent> ent, ref ComponentStartup args)
    {
        TryHide(ent);
    }

    [SubscribeLocalEvent]
    private void OnIgnoreAfterState(Entity<ClientsidePleaseIgnoreComponent> ent, ref AfterAutoHandleStateEvent args)
    {
        TryHide(ent);
    }

    private void TryHide(Entity<ClientsidePleaseIgnoreComponent> obj)
    {
        if (_playerManager.LocalEntity is not { } local || TerminatingOrDeleted(local))
            return;

        if (obj.Comp.IgnoreActor != NetEntity.Invalid &&
            obj.Comp.IgnoreActor == GetNetEntity(local) &&
            _spriteQuery.TryComp(obj.Owner, out var sprite))
        {
            _sprite.SetVisible((obj.Owner, sprite), false);
        }
    }

    public bool shouldIgnore(EntityUid uid)
    {
        if (_playerManager.LocalEntity is not { } local || TerminatingOrDeleted(local))
            return false;

        return _ignoreQuery.TryGetComponent(uid, out var comp) &&
               comp.IgnoreActor != NetEntity.Invalid &&
               comp.IgnoreActor == GetNetEntity(local);
    }
}
