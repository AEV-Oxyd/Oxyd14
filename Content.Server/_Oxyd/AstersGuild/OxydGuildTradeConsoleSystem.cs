using System.Linq;
using Content.Server._Oxyd.Economy;
using Content.Shared._Oxyd.AstersGuild;
using Content.Shared._Oxyd.Economy;
using Content.Shared.DeviceLinking;
using Content.Shared.DeviceLinking.Components;
using Content.Shared.DeviceLinking.Systems;
using Content.Shared.GameTicking;
using Content.Shared.Storage.Components;
using Robust.Server.GameObjects;
using Robust.Shared.Containers;
using Robust.Shared.Map;
using Robust.Shared.Prototypes;
using Robust.Shared.Timing;
using EconomyBeaconRecv = Content.Server._Oxyd.Economy.OxydTradeBeaconReceivingComponent;
using EconomyBeaconSend = Content.Server._Oxyd.Economy.OxydTradeBeaconSendingComponent;
using GoodEntry = Content.Shared._Oxyd.AstersGuild.OxydTradeGoodEntry;
using OfferEntry = Content.Shared._Oxyd.AstersGuild.OxydTradeOfferEntry;

namespace Content.Server._Oxyd.AstersGuild;

/// <summary>Singleton round state entity component for crew trade requests.</summary>
[RegisterComponent]
public sealed partial class OxydGuildRequestsStateComponent : Component
{
    public List<OxydGuildRequest> Requests = new();
    public int NextRequestId;
}

/// <summary>One crew order request on the merchant queue (Eris trade_orders).</summary>
public sealed class OxydGuildRequest
{
    public int Id;
    public string Item = string.Empty;
    public int Amount;
    public string From = string.Empty;
}

/// <summary>
/// Server backend for the Asters trade console — ports the Eris trade program
/// (code/controllers/subsystems/trade.dm). Stations, goods and offers live in
/// <see cref="OxydTradeStationPrototype"/> YAML, run by <see cref="OxydTradeSystem"/>; this
/// system drives the console window and links nearby trade beacons via DeviceLinkSystem.
/// Spending requires an authenticated PIN session; linked sending beacons pay into the
/// console's linked account.
/// </summary>
public sealed partial class OxydGuildTradeConsoleSystem : EntitySystem
{
    [Dependency] private UserInterfaceSystem _ui = default!;
    [Dependency] private OxydEconomySystem _economy = default!;
    [Dependency] private OxydTradeSystem _trade = default!;
    [Dependency] private OxydTradeBeaconSystem _beacons = default!;
    [Dependency] private SharedContainerSystem _container = default!;
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private DeviceLinkSystem _deviceLink = default!;
    [Dependency] private IGameTiming _timing = default!;

    private static readonly EntProtoId TradeCrate = "OxydTradeCrate";
    private static readonly ProtoId<SourcePortPrototype> TradeConsolePort = "OxydTradeConsole";
    private static readonly ProtoId<SinkPortPrototype> TradeBeaconPort = "OxydTradeBeacon";

    private const float UpdateInterval = 1f;

    private float _updateTimer;

    public override void Update(float frameTime)
    {
        base.Update(frameTime);
        _updateTimer -= frameTime;
        if (_updateTimer > 0)
            return;

        _updateTimer = UpdateInterval;
        var query = EntityQueryEnumerator<OxydActiveTradeConsoleUiComponent, OxydTradeConsoleComponent>();
        while (query.MoveNext(out var uid, out _, out var comp))
        {
            if (!_ui.IsUiOpen(uid, OxydTradeUiKey.Key))
            {
                RemComp<OxydActiveTradeConsoleUiComponent>(uid);
                continue;
            }
            PushState((uid, comp));
        }
    }

    private Entity<OxydGuildRequestsStateComponent> EnsureRequestsState()
    {
        if (TrySingle<OxydGuildRequestsStateComponent>(out var existing) && !TerminatingOrDeleted(existing.Value))
            return existing.Value;

        var uid = Spawn(null, MapCoordinates.Nullspace);
        var comp = EnsureComp<OxydGuildRequestsStateComponent>(uid);
        return (uid, comp);
    }

    [SubscribeLocalEvent]
    private void OnRoundCleanup(RoundRestartCleanupEvent ev)
    {
        if (TrySingle<OxydGuildRequestsStateComponent>(out var state) && !TerminatingOrDeleted(state.Value))
            Del(state.Value);
    }

    [SubscribeLocalEvent]
    private void OnConsoleMapInit(Entity<OxydTradeConsoleComponent> ent, ref MapInitEvent args)
    {
        if (!ent.Comp.RequestConsole)
            AutoLinkConsoleBeacons(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnSendBeaconMapInit(Entity<EconomyBeaconSend> ent, ref MapInitEvent args)
        => AutoLinkBeaconToConsoles(ent.Owner);

    [SubscribeLocalEvent]
    private void OnRecvBeaconMapInit(Entity<EconomyBeaconRecv> ent, ref MapInitEvent args)
        => AutoLinkBeaconToConsoles(ent.Owner);

    [SubscribeLocalEvent]
    private void OnOpened(Entity<OxydTradeConsoleComponent> ent, ref BoundUIOpenedEvent args)
    {
        EnsureComp<OxydActiveTradeConsoleUiComponent>(ent);
        PushState(ent);
    }

    private void AutoLinkConsoleBeacons(EntityUid console)
    {
        if (!TryComp<DeviceLinkSourceComponent>(console, out var source))
            return;

        var cxform = Transform(console);
        var sendQuery = EntityQueryEnumerator<EconomyBeaconSend, DeviceLinkSinkComponent, TransformComponent>();
        while (sendQuery.MoveNext(out var beacon, out _, out var sink, out var bxform))
        {
            if (TerminatingOrDeleted(beacon))
                continue;
            if (cxform.Coordinates.TryDistance(EntityManager, bxform.Coordinates, out var dist) && dist <= source.Range)
                _deviceLink.SaveLinks(null, (console, source), (beacon, sink), [new DeviceLink(TradeConsolePort, TradeBeaconPort)]);
        }

        var recvQuery = EntityQueryEnumerator<EconomyBeaconRecv, DeviceLinkSinkComponent, TransformComponent>();
        while (recvQuery.MoveNext(out var beacon, out _, out var sink, out var bxform))
        {
            if (TerminatingOrDeleted(beacon))
                continue;
            if (cxform.Coordinates.TryDistance(EntityManager, bxform.Coordinates, out var dist) && dist <= source.Range)
                _deviceLink.SaveLinks(null, (console, source), (beacon, sink), [new DeviceLink(TradeConsolePort, TradeBeaconPort)]);
        }
    }

    private void AutoLinkBeaconToConsoles(EntityUid beacon)
    {
        if (!TryComp<DeviceLinkSinkComponent>(beacon, out var sink))
            return;

        var bxform = Transform(beacon);
        var query = EntityQueryEnumerator<OxydTradeConsoleComponent, DeviceLinkSourceComponent, TransformComponent>();
        while (query.MoveNext(out var console, out var comp, out var source, out var cxform))
        {
            if (comp.RequestConsole || TerminatingOrDeleted(console))
                continue;
            if (bxform.Coordinates.TryDistance(EntityManager, cxform.Coordinates, out var dist) && dist <= source.Range)
                _deviceLink.SaveLinks(null, (console, source), (beacon, sink), [new DeviceLink(TradeConsolePort, TradeBeaconPort)]);
        }
    }

    /// <summary>Stations in a fixed order so UI indices stay valid between states.</summary>
    private List<OxydTradeStationRuntime> StationList()
    {
        _trade.EnsureSeeded();
        return _trade.Stations.Values.ToList();
    }

    private OxydTradeStationRuntime? SelectedStation(OxydTradeConsoleComponent comp)
    {
        var stations = StationList();
        return comp.SelectedStation >= 0 && comp.SelectedStation < stations.Count ? stations[comp.SelectedStation] : null;
    }

    /// <summary>Open offers, in the order the UI numbers them.</summary>
    private List<(OxydTradeStationRuntime Station, OxydTradeOfferRuntime Offer)> OpenOffers()
    {
        var offers = new List<(OxydTradeStationRuntime, OxydTradeOfferRuntime)>();
        foreach (var station in StationList())
        {
            if (!station.Discovered)
                continue;

            foreach (var offer in station.Offers.Values)
            {
                if (offer.AmountRemaining > 0 && offer.ExpiresAt > _timing.CurTime)
                    offers.Add((station, offer));
            }
        }

        return offers;
    }

    /// <summary>The account the console is logged into, for display. Spending goes
    /// through <see cref="SessionAccount"/> which additionally binds it to the actor.</summary>
    private OxydMoneyAccountData? ConsoleAccount(OxydTradeConsoleComponent comp)
    {
        if (comp.Account != OxydEconomyConfigPrototype.InvalidAccount)
            return _economy.TryGetAccount(comp.Account, out var acc) ? acc : null;

        return null;
    }

    /// <summary>The logged-in account, but only for the actor who PIN-logged the
    /// console — the component is shared, so without this anyone could spend the
    /// session account (or the old department fallback) without authentication.</summary>
    private OxydMoneyAccountData? SessionAccount(OxydTradeConsoleComponent comp, EntityUid actor)
    {
        if (comp.SessionActor != actor || comp.Account == OxydEconomyConfigPrototype.InvalidAccount)
            return null;

        return _economy.TryGetAccount(comp.Account, out var acc) && !acc.Suspended ? acc : null;
    }

    /// <summary>Console mutations (cart, station, saved carts, request queue) require
    /// the logged-in actor's session; browsing state stays open to everyone.</summary>
    private static bool HasSession(OxydTradeConsoleComponent comp, EntityUid actor)
        => comp.SessionActor == actor;

    private bool BeaconCheck(out string receiving, out string sending)
    {
        var recv = EntityQueryEnumerator<EconomyBeaconRecv>().MoveNext(out _, out _);
        var send = EntityQueryEnumerator<EconomyBeaconSend>().MoveNext(out _, out _);
        receiving = recv ? "✓Receiving Beacon" : "✗No Receiving Beacon";
        sending = send ? "✓Sending Beacon" : "✗No Sending Beacon";
        return recv && send;
    }

    private void PushState(Entity<OxydTradeConsoleComponent> ent)
    {
        var (uid, comp) = ent;
        if (!_ui.IsUiOpen(uid, OxydTradeUiKey.Key))
            return;

        BeaconCheck(out var recv, out var send);
        var account = ConsoleAccount(comp);
        var s = new OxydTradeState
        {
            ReceivingBeacon = recv,
            SendingBeacon = send,
            SelectedStation = comp.SelectedStation,
            Category = comp.Category,
            IsRequestConsole = comp.RequestConsole,
        };

        foreach (var r in EnsureRequestsState().Comp.Requests)
        {
            s.Requests.Add(new OxydTradeRequestEntry
            {
                Id = r.Id, Item = r.Item, Amount = r.Amount, From = r.From,
            });
        }

        foreach (var c in comp.SavedCarts)
            s.SavedCartNames.Add(c.Name);

        var offers = OpenOffers();
        foreach (var st in StationList())
        {
            var stationOffers = offers.Where(o => o.Station == st).ToList();
            s.Stations.Add(new OxydTradeStationEntry
            {
                Name = st.Discovered ? st.Name : "???",
                Nick = st.Id,
                Description = st.Description,
                Discovered = st.Discovered,
                Favor = st.Favor,
                FavorMax = st.FavorMax,
                OfferSecondsLeft = stationOffers.Count == 0
                    ? 0
                    : (int)stationOffers.Max(o => (o.Offer.ExpiresAt - _timing.CurTime).TotalSeconds),
            });
        }

        if (SelectedStation(comp) is { } selected)
        {
            s.SelectedName = selected.Name;
            s.SelectedDesc = selected.Description;
            var goods = selected.Goods.Values.ToList();
            s.Categories.AddRange(goods.Select(g => g.Category).Distinct());
            for (var i = 0; i < goods.Count; i++)
            {
                var g = goods[i];
                if (comp.Category != null && g.Category != comp.Category)
                    continue;

                s.Goods.Add(new GoodEntry
                {
                    Id = i, Name = g.Name, Price = g.Price, Available = g.Stock,
                    InCart = comp.Cart.GetValueOrDefault(i),
                });
            }

            foreach (var (id, n) in comp.Cart)
            {
                if (id < 0 || id >= goods.Count)
                    continue;

                var g = goods[id];
                s.CartCount += n;
                s.CartTotal += n * g.Price;
                s.CartLines.Add($"{g.Name} x{n} — {n * g.Price}cr");
            }
        }

        for (var i = 0; i < offers.Count; i++)
        {
            var (station, offer) = offers[i];
            s.Offers.Add(new OfferEntry
            {
                Id = i, Station = station.Name, Name = offer.Name, Price = offer.Price,
                Amount = offer.AmountRemaining,
                SecondsLeft = (int)(offer.ExpiresAt - _timing.CurTime).TotalSeconds,
            });
        }

        s.Log.AddRange(comp.Log);
        _ui.SetUiState(uid, OxydTradeUiKey.Key, s);

        // Account identity and balance are per-session data — the shared state would
        // leak them to every bystander with the window open, so they go out as a
        // per-actor message that only the logged-in actor receives real values for.
        foreach (var actor in _ui.GetActors(uid, OxydTradeUiKey.Key))
        {
            var isSession = comp.SessionActor == actor;
            _ui.ServerSendUiMessage(uid, OxydTradeUiKey.Key,
                new OxydTradeSessionMessage
                {
                    Balance = isSession ? account?.Balance ?? 0 : 0,
                    IsSessionActor = isSession,
                    HasAccount = isSession && account != null,
                    AccountNumber = isSession ? account?.AccountNumber : null,
                    AccountName = isSession ? account?.OwnerName ?? string.Empty : string.Empty,
                }, actor);
        }
    }

    /// <summary>Closing the window clears the interactive spending session so the next
    /// bystander must authenticate with a PIN; the linked payout account remains recorded
    /// for device-linked sending beacons (receiving only).</summary>
    [SubscribeLocalEvent]
    private void OnClosed(Entity<OxydTradeConsoleComponent> ent, ref BoundUIClosedEvent args)
    {
        if (ent.Comp.SessionActor == args.Actor)
            ent.Comp.SessionActor = EntityUid.Invalid;

        if (!_ui.IsUiOpen(ent.Owner, OxydTradeUiKey.Key))
            RemComp<OxydActiveTradeConsoleUiComponent>(ent.Owner);
    }

    [SubscribeLocalEvent]
    private void OnSetAccount(Entity<OxydTradeConsoleComponent> ent, ref OxydTradeSetAccountMessage msg)
    {
        if (ent.Comp.RequestConsole)
            return;

        if (!_economy.TryLogin(msg.AccountNumber, msg.Pin, out var acc, "TradeConsole", msg.Actor))
        {
            ent.Comp.Log.Add($"[Account] login to #{msg.AccountNumber} failed");
            PushState(ent);
            return;
        }

        // Single session per console: a new login takes over from whoever was logged in.
        ent.Comp.Account = acc.AccountNumber;
        ent.Comp.SessionActor = msg.Actor;
        if (TryComp<DeviceLinkSourceComponent>(ent.Owner, out var source))
        {
            foreach (var sink in _deviceLink.GetLinkedSinks((ent.Owner, source), TradeConsolePort))
                _beacons.SyncLinkedConsoleAccount(sink, acc.AccountNumber);
        }

        ent.Comp.Log.Add($"[Account] now using #{acc.AccountNumber} {acc.OwnerName}");
        PushState(ent);
    }

    [SubscribeLocalEvent]
    private void OnSelectStation(Entity<OxydTradeConsoleComponent> ent, ref OxydTradeSelectStationMessage msg)
    {
        if (!HasSession(ent.Comp, msg.Actor))
            return;

        var stations = StationList();
        if (msg.Index < 0 || msg.Index >= stations.Count || !stations[msg.Index].Discovered)
            return;

        ent.Comp.SelectedStation = msg.Index;
        ent.Comp.Category = null;
        ent.Comp.Cart.Clear();
        PushState(ent);
    }

    [SubscribeLocalEvent]
    private void OnSelectCategory(Entity<OxydTradeConsoleComponent> ent, ref OxydTradeSelectCategoryMessage msg)
    {
        if (!HasSession(ent.Comp, msg.Actor))
            return;

        ent.Comp.Category = msg.Category;
        PushState(ent);
    }

    [SubscribeLocalEvent]
    private void OnCartAdjust(Entity<OxydTradeConsoleComponent> ent, ref OxydTradeCartAdjustMessage msg)
    {
        if (!HasSession(ent.Comp, msg.Actor) || SelectedStation(ent.Comp) is not { } st)
            return;

        var goods = st.Goods.Values.ToList();
        if (msg.GoodId < 0 || msg.GoodId >= goods.Count)
            return;

        var cart = ent.Comp.Cart;
        var n = msg.Delta == 0 ? 0 : Math.Clamp(cart.GetValueOrDefault(msg.GoodId) + msg.Delta, 0, goods[msg.GoodId].Stock);
        if (n == 0)
            cart.Remove(msg.GoodId);
        else
            cart[msg.GoodId] = n;

        PushState(ent);
    }

    [SubscribeLocalEvent]
    private void OnResetCart(Entity<OxydTradeConsoleComponent> ent, ref OxydTradeResetCartMessage msg)
    {
        if (!HasSession(ent.Comp, msg.Actor))
            return;

        ent.Comp.Cart.Clear();
        PushState(ent);
    }

    /// <summary>Eris "Create Order": the console's account pays and the goods arrive in a
    /// crate on the receiving beacon.</summary>
    [SubscribeLocalEvent]
    private void OnCreateOrder(Entity<OxydTradeConsoleComponent> ent, ref OxydTradeCreateOrderMessage msg)
    {
        var comp = ent.Comp;
        // Crew request consoles only file requests — they can't spend.
        if (comp.RequestConsole || comp.Cart.Count == 0 || SelectedStation(comp) is not { } st ||
            !HasSession(comp, msg.Actor))
            return;

        if (SessionAccount(comp, msg.Actor) is not { } account)
        {
            comp.Log.Add("[Order] not logged in");
            PushState(ent);
            return;
        }

        // Resolve the receiving beacon before charging — goods must have somewhere to go.
        if (NearestReceivingBeacon(ent.Owner) is not { } dropBeacon)
        {
            comp.Log.Add("[Order] no receiving beacon");
            PushState(ent);
            return;
        }

        var goods = st.Goods.Values.ToList();
        var wants = new Dictionary<string, int>();
        foreach (var (id, n) in comp.Cart)
        {
            if (id >= 0 && id < goods.Count)
                wants[goods[id].Product] = n;
        }

        if (!_trade.TryPurchase(st.Id, wants, account.AccountNumber, "TradeConsole", out var total, out var taken, out var error))
        {
            comp.Log.Add($"[Order] {st.Name}: {error}");
            PushState(ent);
            return;
        }

        var at = Transform(dropBeacon).Coordinates;

        // Eris delivers a shipping crate on the receiving beacon (order.dm).
        var crate = Spawn(TradeCrate, at);
        TryComp(crate, out EntityStorageComponent? storage);
        var delivered = new List<string>();
        foreach (var (product, take) in taken)
        {
            for (var i = 0; i < take; i++)
            {
                var item = Spawn(product, at);
                if (storage != null)
                    _container.Insert(item, storage.Contents);
            }

            delivered.Add($"{st.Goods[product].Name} x{take}");
        }

        comp.Log.Add($"[Order] {st.Name}: {string.Join(", ", delivered)} — {total}cr");
        comp.Cart.Clear();
        PushState(ent);
    }

    /// <summary>Eris offer send: the nearest sending beacon exports the matching goods and the
    /// console's account is paid.</summary>
    [SubscribeLocalEvent]
    private void OnSendOffer(Entity<OxydTradeConsoleComponent> ent, ref OxydTradeSendOfferMessage msg)
    {
        var comp = ent.Comp;
        if (comp.RequestConsole)
            return;

        var offers = OpenOffers();
        if (msg.OfferId < 0 || msg.OfferId >= offers.Count ||
            !HasSession(comp, msg.Actor) ||
            SessionAccount(comp, msg.Actor) is not { } account)
            return;

        var (station, offer) = offers[msg.OfferId];
        if (NearestSendingBeacon(ent.Owner) is not { } beacon)
            return;

        if (!_trade.TryFulfillOffersNear(beacon, 1.5f, account.AccountNumber, false, out var paid, out var error,
                (station.Id, offer.Product)))
        {
            comp.Log.Add($"[Offer] {station.Name}: {error}");
            PushState(ent);
            return;
        }

        comp.Log.Add($"[Offer] {station.Name}: {offer.Name} x{offer.AmountOriginal} — +{paid}cr");
        PushState(ent);
    }

    private EntityUid? NearestReceivingBeacon(EntityUid console)
    {
        if (TryComp<DeviceLinkSourceComponent>(console, out var source))
        {
            foreach (var sink in _deviceLink.GetLinkedSinks((console, source), TradeConsolePort))
            {
                if (!TerminatingOrDeleted(sink) && HasComp<EconomyBeaconRecv>(sink))
                    return sink;
            }
        }

        EntityUid? beacon = null;
        var bestDist = float.MaxValue;
        var myPos = _transform.GetWorldPosition(console);
        var query = EntityQueryEnumerator<EconomyBeaconRecv, TransformComponent>();
        while (query.MoveNext(out var uid, out _, out var xform))
        {
            var d = (_transform.GetWorldPosition(xform) - myPos).LengthSquared();
            if (d >= bestDist)
                continue;

            bestDist = d;
            beacon = uid;
        }

        return beacon;
    }

    private EntityUid? NearestSendingBeacon(EntityUid console)
    {
        if (TryComp<DeviceLinkSourceComponent>(console, out var source))
        {
            foreach (var sink in _deviceLink.GetLinkedSinks((console, source), TradeConsolePort))
            {
                if (!TerminatingOrDeleted(sink) && HasComp<EconomyBeaconSend>(sink))
                    return sink;
            }
        }

        EntityUid? beacon = null;
        var bestDist = float.MaxValue;
        var myPos = _transform.GetWorldPosition(console);
        var query = EntityQueryEnumerator<EconomyBeaconSend, TransformComponent>();
        while (query.MoveNext(out var uid, out _, out var xform))
        {
            var d = (_transform.GetWorldPosition(xform) - myPos).LengthSquared();
            if (d >= bestDist)
                continue;

            bestDist = d;
            beacon = uid;
        }

        return beacon;
    }

    /// <summary>Eris saved_carts: snapshot the cart under a name.</summary>
    [SubscribeLocalEvent]
    private void OnSaveCart(Entity<OxydTradeConsoleComponent> ent, ref OxydTradeSaveCartMessage msg)
    {
        var comp = ent.Comp;
        if (!HasSession(comp, msg.Actor) || comp.Cart.Count == 0 || string.IsNullOrWhiteSpace(msg.Name) || SelectedStation(comp) is not { } st)
            return;

        var name = msg.Name.Trim();
        comp.SavedCarts.RemoveAll(c => c.Name == name);
        comp.SavedCarts.Add(new OxydSavedCart
        {
            Name = name,
            Station = st.Id,
            Items = new Dictionary<int, int>(comp.Cart),
        });
        PushState(ent);
    }

    /// <summary>Eris cart load: return to the cart's station and restore it.</summary>
    [SubscribeLocalEvent]
    private void OnLoadCart(Entity<OxydTradeConsoleComponent> ent, ref OxydTradeLoadCartMessage msg)
    {
        var comp = ent.Comp;
        if (!HasSession(comp, msg.Actor) || msg.Index < 0 || msg.Index >= comp.SavedCarts.Count)
            return;

        var saved = comp.SavedCarts[msg.Index];
        var index = StationList().FindIndex(s => s.Id == saved.Station);
        if (index < 0)
            return;

        comp.SelectedStation = index;
        comp.Category = null;
        comp.Cart.Clear();
        foreach (var (k, v) in saved.Items)
            comp.Cart[k] = v;
        PushState(ent);
    }

    [SubscribeLocalEvent]
    private void OnDeleteSavedCart(Entity<OxydTradeConsoleComponent> ent, ref OxydTradeDeleteSavedCartMessage msg)
    {
        if (!HasSession(ent.Comp, msg.Actor) || msg.Index < 0 || msg.Index >= ent.Comp.SavedCarts.Count)
            return;

        ent.Comp.SavedCarts.RemoveAt(msg.Index);
        PushState(ent);
    }

    /// <summary>Eris trade_orders: crew console pushes a request onto the merchant queue.</summary>
    [SubscribeLocalEvent]
    private void OnSubmitRequest(Entity<OxydTradeConsoleComponent> ent, ref OxydTradeSubmitRequestMessage msg)
    {
        // Requests come from the crew request console only.
        if (!ent.Comp.RequestConsole)
            return;

        var item = msg.Item.Trim();
        if (item.Length == 0 || item.Length > 64)
            return;

        AddRequest(item, msg.Amount, "crew console");
    }

    /// <summary>Merchant clears a request once ordered/fulfilled (Eris order_requests).</summary>
    [SubscribeLocalEvent]
    private void OnCompleteRequest(Entity<OxydTradeConsoleComponent> ent, ref OxydTradeCompleteRequestMessage msg)
    {
        if (ent.Comp.RequestConsole || !HasSession(ent.Comp, msg.Actor))
            return;

        var reqState = EnsureRequestsState().Comp;
        var id = msg.Id;
        var r = reqState.Requests.Find(x => x.Id == id);
        if (r == null)
            return;

        reqState.Requests.Remove(r);
        ent.Comp.Log.Add($"[Request] fulfilled: {r.Item} x{r.Amount}");
        PushState(ent);
    }

    /// <summary>Debug/testing hook (guild:submitrequest): enqueue a crew request as if a
    /// request console submitted it — BUI LineEdits can't be driven in the test client.</summary>
    public void DebugSubmitRequest(string item, int amount, string from)
    {
        AddRequest(item.Trim(), amount, from);
    }

    private void AddRequest(string item, int amount, string from)
    {
        var reqState = EnsureRequestsState().Comp;
        reqState.Requests.Add(new OxydGuildRequest
        {
            Id = reqState.NextRequestId++,
            Item = item,
            Amount = Math.Clamp(amount, 1, 50),
            From = from,
        });

        var query = EntityQueryEnumerator<OxydActiveTradeConsoleUiComponent, OxydTradeConsoleComponent>();
        while (query.MoveNext(out var uid, out _, out var comp))
            PushState((uid, comp));
    }
}
