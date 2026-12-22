using Content.Shared._Oxyd.Framework.RadialMenu;
using Robust.Server.Player;
using Robust.Shared.Enums;
using Robust.Shared.Player;
using Robust.Shared.Timing;

namespace Content.Server._Oxyd.Framework.RadialMenu;

public sealed partial class ServerRadialMenuSystem : SharedRadialMenuSystem
{
    [Dependency] private IGameTiming _timing = default!;
    [Dependency] private IPlayerManager _playerManager = default!;

    private const int MaxPendingRequestsPerPlayer = 5;
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(5);

    private readonly Dictionary<Guid, PendingRequest> _pending = new();
    private readonly Dictionary<ICommonSession, int> _playerRequestCount = new();

    public override void Initialize()
    {
        base.Initialize();
        _playerManager.PlayerStatusChanged += OnPlayerStatusChanged;
    }

    public override void Shutdown()
    {
        base.Shutdown();
        _playerManager.PlayerStatusChanged -= OnPlayerStatusChanged;
    }

    public override void Update(float frameTime)
    {
        base.Update(frameTime);

        Timer += frameTime;
        if (Timer < 60f)
            return;

        Timer = 0f;

        var now = _timing.CurTime;
        List<Guid>? toRemove = null;

        foreach (var (id, request) in _pending)
        {
            if (now - request.CreationTime > DefaultTimeout)
            {
                toRemove ??= new List<Guid>();
                toRemove.Add(id);
            }
        }

        if (toRemove == null)
            return;

        foreach (var id in toRemove)
        {
            if (_pending.Remove(id, out var request))
            {
                DecrementPlayerCount(request.Player);
                RaiseNetworkEvent(new RadialMenuCloseEvent { RequestId = id }, request.Player);
                request.OnCancel?.Invoke();
            }
        }
    }

    public override Guid? ShowRadial(
        ICommonSession player,
        List<RadialMenuOption> options,
        Action<RadialBaseSelection> callback,
        EntityUid? target = null,
        bool server = true,
        bool client = true,
        bool forceChoice = false,
        Action? onCancel = null)
    {
        if (!server)
            return null;

        var count = _playerRequestCount.GetValueOrDefault(player);
        if (count >= MaxPendingRequestsPerPlayer)
        {
            Log.Warning($"Player {player.Name} reached max pending radial menu requests ({MaxPendingRequestsPerPlayer}). Ignoring new request.");
            return null;
        }

        var id = Guid.NewGuid();
        _pending[id] = new PendingRequest(callback, options, _timing.CurTime, player, target, onCancel);
        _playerRequestCount[player] = count + 1;

        RaiseNetworkEvent(new RadialMenuOpenEvent
        {
            RequestId = id,
            Options = options,
            Target = GetNetEntity(target),
            ForceChoice = forceChoice
        }, player);

        return id;
    }

    /// <summary>
    /// Cancels a pending radial menu request on the server.
    /// </summary>
    public bool CancelRadial(Guid requestId, bool invokeCancel = false)
    {
        if (!_pending.Remove(requestId, out var request))
            return false;

        DecrementPlayerCount(request.Player);
        RaiseNetworkEvent(new RadialMenuCloseEvent { RequestId = requestId }, request.Player);
        if (invokeCancel)
            request.OnCancel?.Invoke();

        return true;
    }

    [SubscribeNetworkEvent]
    private void OnSelection(RadialMenuSelectionEvent ev, EntitySessionEventArgs args)
    {
        if (!_pending.TryGetValue(ev.RequestId, out var request))
            return;

        if (request.Player != args.SenderSession)
        {
            Log.Warning($"RadialMenu: session {args.SenderSession.Name} attempted to respond to request {ev.RequestId} owned by {request.Player.Name}.");
            return;
        }

        _pending.Remove(ev.RequestId);
        DecrementPlayerCount(request.Player);

        if (ev.SelectedIndex < 0 || ev.SelectedIndex >= request.Options.Count)
        {
            Log.Error($"RadialMenu: client sent out-of-range index {ev.SelectedIndex} for request {ev.RequestId}.");
            request.OnCancel?.Invoke();
            return;
        }

        request.Callback(new RadialBaseSelection { Index = ev.SelectedIndex, Options = request.Options });
    }

    [SubscribeNetworkEvent]
    private void OnCancel(RadialMenuCancelEvent ev, EntitySessionEventArgs args)
    {
        if (!_pending.TryGetValue(ev.RequestId, out var request))
            return;

        if (request.Player != args.SenderSession)
            return;

        _pending.Remove(ev.RequestId);
        DecrementPlayerCount(request.Player);
        request.OnCancel?.Invoke();
    }

    private void OnPlayerStatusChanged(object? sender, SessionStatusEventArgs args)
    {
        if (args.NewStatus != SessionStatus.Disconnected)
            return;

        List<Guid>? toRemove = null;
        foreach (var (id, request) in _pending)
        {
            if (request.Player == args.Session)
            {
                toRemove ??= new List<Guid>();
                toRemove.Add(id);
            }
        }

        if (toRemove == null)
            return;

        foreach (var id in toRemove)
        {
            if (_pending.Remove(id, out var request))
            {
                DecrementPlayerCount(request.Player);
                RaiseNetworkEvent(new RadialMenuCloseEvent { RequestId = id }, request.Player);
                request.OnCancel?.Invoke();
            }
        }
    }

    private void DecrementPlayerCount(ICommonSession player)
    {
        if (!_playerRequestCount.TryGetValue(player, out var count))
            return;

        if (count <= 1)
            _playerRequestCount.Remove(player);
        else
            _playerRequestCount[player] = count - 1;
    }

    protected override void OpenMenu(Guid requestId, List<RadialMenuOption> options, bool forceChoice = false, EntityUid? target = null) { }
}
