using System.Diagnostics.CodeAnalysis;
using System.Linq;
using Content.Server.Cargo.Systems;
using Content.Shared._Oxyd.Economy;
using Content.Shared.GameTicking;
using Content.Shared.Mobs.Components;
using Robust.Shared.Map;
using Robust.Shared.Prototypes;
using Robust.Shared.Random;
using Robust.Shared.Timing;

namespace Content.Server._Oxyd.Economy;

/// <summary>Singleton round state entity component for <see cref="OxydTradeSystem"/>.</summary>
[RegisterComponent]
public sealed partial class OxydTradeStateComponent : Component
{
    public Dictionary<string, OxydTradeStationRuntime> Stations = new();
    public List<OxydTradeOrderRuntime> Orders = new();
    public List<OxydTradeLogRuntime> Logs = new();
    public int NextOrderId = 1;
    public int NextLogId = 1;
    public bool Seeded;
    public TimeSpan NextRestock;
    public Dictionary<EntityUid, TimeSpan> NextOfferScanByBeacon = new();
}

/// <summary>
/// Eris SStrade slice — discovered stations, cart, order queue, offers, export logs.
/// Buys debit Guild (or requester+fee); offer exports credit linked account (+ Guild cut if slave).
/// </summary>
public sealed partial class OxydTradeSystem : EntitySystem
{
    [Dependency] private OxydEconomySystem _economy = default!;
    [Dependency] private EntityLookupSystem _lookup = default!;
    [Dependency] private PricingSystem _pricing = default!;
    [Dependency] private IPrototypeManager _protos = default!;
    [Dependency] private IGameTiming _timing = default!;
    [Dependency] private IRobustRandom _random = default!;

    public const float HandlingFee = 0.1f;

    private static readonly TimeSpan RestockInterval = TimeSpan.FromMinutes(6);
    private static readonly TimeSpan OfferScanCooldown = TimeSpan.FromSeconds(3);

    public IReadOnlyDictionary<string, OxydTradeStationRuntime> Stations => EnsureState().Comp.Stations;
    public IReadOnlyList<OxydTradeOrderRuntime> Orders => EnsureState().Comp.Orders;
    public IReadOnlyList<OxydTradeLogRuntime> Logs => EnsureState().Comp.Logs;

    public override void Update(float frameTime)
    {
        base.Update(frameTime);
        EnsureSeeded();
        var state = EnsureState().Comp;
        if (_timing.CurTime < state.NextRestock)
            return;

        state.NextRestock = _timing.CurTime + RestockInterval;
        RestockTick();
    }

    private Entity<OxydTradeStateComponent> EnsureState()
    {
        if (TrySingle<OxydTradeStateComponent>(out var existing) && !TerminatingOrDeleted(existing.Value))
            return existing.Value;

        var uid = Spawn(null, MapCoordinates.Nullspace);
        var comp = EnsureComp<OxydTradeStateComponent>(uid);
        comp.NextRestock = _timing.CurTime + RestockInterval;
        return (uid, comp);
    }

    [SubscribeLocalEvent]
    private void OnRoundCleanup(RoundRestartCleanupEvent ev)
    {
        if (TrySingle<OxydTradeStateComponent>(out var state) && !TerminatingOrDeleted(state.Value))
            Del(state.Value);
    }

    [SubscribeLocalEvent]
    private void OnBeaconTerminating(Entity<OxydTradeBeaconSendingComponent> ent, ref EntityTerminatingEvent args)
    {
        if (TrySingle<OxydTradeStateComponent>(out var state) && !TerminatingOrDeleted(state.Value))
            state.Value.Comp.NextOfferScanByBeacon.Remove(ent.Owner);
    }

    public void EnsureSeeded()
    {
        var state = EnsureState().Comp;
        if (state.Seeded)
            return;

        foreach (var proto in _protos.EnumeratePrototypes<OxydTradeStationPrototype>())
        {
            if (!state.Stations.ContainsKey(proto.ID))
                state.Stations[proto.ID] = CreateRuntime(proto);
        }

        state.Seeded = true;
    }

    private OxydTradeStationRuntime CreateRuntime(OxydTradeStationPrototype proto)
    {
        var rt = new OxydTradeStationRuntime
        {
            Id = proto.ID,
            Name = proto.Name,
            Description = proto.Description,
            Discovered = proto.StartDiscovered,
            BaseIncome = proto.BaseIncome,
            FavorMax = proto.FavorMax,
            Wealth = 0,
            Favor = 0,
        };

        foreach (var good in proto.Inventory)
        {
            var price = (int)MathF.Ceiling(good.Price * proto.Markup);
            rt.Goods[good.Product.Id] = new OxydTradeGoodRuntime
            {
                Product = good.Product.Id,
                Name = string.IsNullOrWhiteSpace(good.Name) ? good.Product.Id : good.Name,
                Category = good.Category,
                Price = price,
                Stock = good.Stock,
            };
        }

        foreach (var offer in proto.Offers)
        {
            rt.Offers[offer.Product.Id] = new OxydTradeOfferRuntime
            {
                Product = offer.Product.Id,
                Name = string.IsNullOrWhiteSpace(offer.Name) ? offer.Product.Id : offer.Name,
                Price = offer.Price,
                AmountRemaining = offer.Amount,
                AmountOriginal = offer.Amount,
                ExpiresAt = _timing.CurTime + offer.Duration,
            };
        }

        return rt;
    }

    public bool TryGetStation(string id, [NotNullWhen(true)] out OxydTradeStationRuntime? station)
        => EnsureState().Comp.Stations.TryGetValue(id, out station) && station.Discovered;

    /// <summary>Cart lives on the loader (PDA) so entity deletion cleans it up.</summary>
    public List<OxydTradeCartLineRuntime> GetCart(EntityUid loader)
        => EnsureComp<OxydTradeCartComponent>(loader).Lines;

    public void ClearCart(EntityUid loader) => GetCart(loader).Clear();

    public bool TryAddToCart(EntityUid loader, string stationId, string product, int amount, [NotNullWhen(false)] out string? error)
    {
        error = null;
        EnsureSeeded();
        if (amount <= 0)
        {
            error = "Invalid amount";
            return false;
        }

        if (!TryGetStation(stationId, out var station) || !station.Goods.TryGetValue(product, out var good))
        {
            error = "Unknown good";
            return false;
        }

        if (good.Stock < amount)
        {
            error = "Insufficient stock";
            return false;
        }

        var cart = GetCart(loader);
        var existing = cart.FirstOrDefault(c => c.StationId == stationId && c.Product == product);
        if (existing != null)
        {
            if (existing.Amount + amount > good.Stock)
            {
                error = "Insufficient stock";
                return false;
            }

            existing.Amount += amount;
        }
        else
        {
            cart.Add(new OxydTradeCartLineRuntime
            {
                StationId = stationId,
                Product = product,
                Name = good.Name,
                Price = good.Price,
                Amount = amount,
            });
        }

        return true;
    }

    public bool TryRemoveFromCart(EntityUid loader, string stationId, string product, int amount)
    {
        var cart = GetCart(loader);
        var existing = cart.FirstOrDefault(c => c.StationId == stationId && c.Product == product);
        if (existing == null)
            return false;

        existing.Amount -= Math.Max(1, amount);
        if (existing.Amount <= 0)
            cart.Remove(existing);
        return true;
    }

    public int CartTotal(EntityUid loader) => GetCart(loader).Sum(c => c.Price * c.Amount);

    public bool TryPlaceOrder(EntityUid loader, int requestingAccount, string reason, [NotNullWhen(true)] out OxydTradeOrderRuntime? order, [NotNullWhen(false)] out string? error)
    {
        order = null;
        error = null;
        EnsureSeeded();

        var cart = GetCart(loader);
        if (cart.Count == 0)
        {
            error = "Cart empty";
            return false;
        }

        if (!_economy.TryGetAccount(requestingAccount, out var acct) || acct.Suspended)
        {
            error = "Account unavailable";
            return false;
        }

        // Validate stock snapshot
        foreach (var line in cart)
        {
            if (!TryGetStation(line.StationId, out var st) || !st.Goods.TryGetValue(line.Product, out var good) || good.Stock < line.Amount)
            {
                error = $"Out of stock: {line.Name}";
                return false;
            }
        }

        var cost = cart.Sum(c => c.Price * c.Amount);
        var isGuild = acct.IsDepartment && acct.DepartmentId == _economy.Config.EmployerGuild;
        var fee = isGuild ? 0 : (int)MathF.Ceiling(cost * HandlingFee);

        var state = EnsureState().Comp;
        order = new OxydTradeOrderRuntime
        {
            OrderId = $"order_{state.NextOrderId++}",
            Reason = string.IsNullOrWhiteSpace(reason) ? "Trade order" : reason.Trim(),
            Cost = cost,
            Fee = fee,
            RequestingAccount = requestingAccount,
            RequestingName = acct.OwnerName,
            Lines = cart.Select(c => c.Clone()).ToList(),
            CreatedAt = _timing.CurTime,
        };
        state.Orders.Add(order);
        ClearCart(loader);
        LogEntry("Order", acct.OwnerName, order.ContentsSummary, cost + fee);
        return true;
    }

    public bool TryCancelOrder(string orderId, int actorAccount, [NotNullWhen(false)] out string? error)
    {
        error = null;
        var state = EnsureState().Comp;
        var order = state.Orders.FirstOrDefault(o => o.OrderId == orderId);
        if (order == null)
        {
            error = "Unknown order";
            return false;
        }

        if (actorAccount != OxydEconomyConfigPrototype.InvalidAccount && order.RequestingAccount != actorAccount)
        {
            error = "Not your order";
            return false;
        }

        if (order.Fulfilled)
        {
            error = "Already fulfilled";
            return false;
        }

        state.Orders.Remove(order);
        return true;
    }

    /// <summary>Purchase an order at a receiving beacon — debit requester (or Guild), spawn goods.
    /// fulfillerAccounts: the fulfiller's personal/department accounts — one must be the
    /// requester or the Guild, otherwise anyone could deliver someone else's order.</summary>
    public bool TryFulfillOrder(string orderId, EntityCoordinates dropAt, int[]? fulfillerAccounts, [NotNullWhen(false)] out string? error)
    {
        error = null;
        EnsureSeeded();

        var state = EnsureState().Comp;
        var order = state.Orders.FirstOrDefault(o => o.OrderId == orderId);
        if (order == null || order.Fulfilled)
        {
            error = "Order unavailable";
            return false;
        }

        if (!_economy.TryGetAccount(order.RequestingAccount, out var requester) || requester.Suspended)
        {
            error = "Requester account unavailable";
            return false;
        }

        var guild = _economy.FindDepartmentAccount(_economy.Config.EmployerGuild);
        if (guild == null)
        {
            error = "Guild account missing";
            return false;
        }

        // Ownership: only the requester themselves or the Guild can pick the order up.
        if (fulfillerAccounts == null ||
            !fulfillerAccounts.Any(a => a == order.RequestingAccount || a == guild.AccountNumber))
        {
            error = "Not authorized to fulfill this order";
            return false;
        }

        var total = order.Cost + order.Fee;
        var isGuild = requester.IsDepartment && requester.DepartmentId == _economy.Config.EmployerGuild;

        // Reserve stock
        foreach (var line in order.Lines)
        {
            if (!TryGetStation(line.StationId, out var st) || !st.Goods.TryGetValue(line.Product, out var good) || good.Stock < line.Amount)
            {
                error = $"Out of stock: {line.Name}";
                return false;
            }
        }

        // Product ids come from station YAML — refuse to charge for anything that can't spawn.
        foreach (var line in order.Lines)
        {
            if (!_protos.TryIndex<EntityPrototype>(line.Product, out _))
            {
                error = $"Invalid product: {line.Product}";
                return false;
            }
        }

        if (isGuild)
        {
            if (!_economy.TryAdjust(guild.AccountNumber, -order.Cost, $"Trade buy {order.OrderId}", "TradeBeacon"))
            {
                error = "Guild funds insufficient";
                return false;
            }
        }
        else
        {
            // Fee is the Guild's cut; the goods cost goes to the station (Cargo)
            // rather than also being pocketed by the Guild.
            var costDest = _economy.FindDepartmentAccount(_economy.Config.EmployerCargo) ?? guild;
            if (!_economy.TryGetAccount(order.RequestingAccount, out var reqAcc) ||
                reqAcc.Balance < order.Fee + order.Cost)
            {
                error = "Insufficient funds";
                return false;
            }

            if (order.Fee > 0 &&
                !_economy.TryTransfer(order.RequestingAccount, guild.AccountNumber, order.Fee, $"Trade order fee {order.OrderId}", "TradeBeacon", out error))
            {
                error ??= "Payment failed";
                return false;
            }

            if (!_economy.TryTransfer(order.RequestingAccount, costDest.AccountNumber, order.Cost, $"Trade order {order.OrderId}", "TradeBeacon", out error))
            {
                // Refund the fee so a half-failed payment doesn't charge it per retry.
                _economy.TryTransfer(guild.AccountNumber, order.RequestingAccount, order.Fee, $"Refund trade fee {order.OrderId}", "TradeBeacon", out _);
                error ??= "Payment failed";
                return false;
            }
        }

        // Mark fulfilled before spawning: a spawn failure must not leave a paid,
        // retryable order that would double-charge on the next attempt.
        order.Fulfilled = true;
        foreach (var line in order.Lines)
        {
            var st = state.Stations[line.StationId];
            var good = st.Goods[line.Product];
            var delivered = 0;

            for (var i = 0; i < line.Amount; i++)
            {
                Spawn(line.Product, dropAt);
                good.Stock -= 1;
                delivered++;
            }

            st.Wealth += line.Price * delivered;
            st.Favor = Math.Min(st.Favor + line.Price * delivered, st.FavorMax);
        }

        LogEntry("Shipping", requester.OwnerName, order.ContentsSummary, total);
        return true;
    }

    /// <summary>Buy goods from a station straight away: charge the account, take the stock.
    /// Returns how many of each product were taken; the caller delivers them.</summary>
    public bool TryPurchase(
        string stationId,
        IReadOnlyDictionary<string, int> wants,
        int account,
        string terminal,
        out int total,
        out Dictionary<string, int> taken,
        [NotNullWhen(false)] out string? error)
    {
        total = 0;
        taken = new Dictionary<string, int>();
        EnsureSeeded();
        if (!TryGetStation(stationId, out var station))
        {
            error = "Unknown station";
            return false;
        }

        // Charge only what can be delivered; stock is shared with every console and PDA.
        foreach (var (product, amount) in wants)
        {
            if (!station.Goods.TryGetValue(product, out var good))
                continue;

            var take = Math.Min(amount, good.Stock);
            if (take <= 0)
                continue;

            taken[product] = take;
            total += take * good.Price;
        }

        if (total <= 0)
        {
            error = "Nothing in stock";
            return false;
        }

        // Same guard as TryFulfillOrder — never charge for a product that can't spawn.
        foreach (var product in taken.Keys)
        {
            if (!_protos.TryIndex<EntityPrototype>(product, out _))
            {
                error = $"Invalid product: {product}";
                return false;
            }
        }

        if (!_economy.TryAdjust(account, -total, $"Trade order {station.Name}", terminal))
        {
            error = "Insufficient funds";
            return false;
        }

        foreach (var (product, take) in taken)
        {
            var good = station.Goods[product];
            good.Stock -= take;
            station.Wealth += take * good.Price;
            station.Favor = Math.Min(station.Favor + take * good.Price, station.FavorMax);
        }

        error = null;
        return true;
    }

    /// <summary>Fulfill all matching offers using entities near a sending beacon.
    /// <paramref name="only"/> limits the export to one station's offer for one product.</summary>
    public bool TryFulfillOffersNear(
        EntityUid beacon,
        float range,
        int payoutAccount,
        bool slaveCut,
        out int paidTotal,
        [NotNullWhen(false)] out string? error,
        (string Station, string Product)? only = null)
    {
        paidTotal = 0;
        error = null;
        EnsureSeeded();

        var state = EnsureState().Comp;
        var now = _timing.CurTime;
        if (state.NextOfferScanByBeacon.TryGetValue(beacon, out var nextAllowed) && now < nextAllowed)
        {
            error = "Offer scan cooling down";
            return false;
        }

        // Record cooldown before scanning so repeated empty scans cannot bypass rate limiting.
        state.NextOfferScanByBeacon[beacon] = now + OfferScanCooldown;

        if (!_economy.TryGetAccount(payoutAccount, out var payout) || payout.Suspended)
        {
            error = "Payout account unavailable";
            return false;
        }

        var xform = Transform(beacon);
        var beaconParent = xform.ParentUid;
        // Uncontained only: the default flags also return items inside lockers, bags,
        // pockets and worn containers, which must never be deleted for an export.
        var nearby = _lookup.GetEntitiesInRange(xform.Coordinates, range, LookupFlags.Uncontained);
        // Group by prototype id
        var byProto = new Dictionary<string, List<EntityUid>>();
        foreach (var ent in nearby)
        {
            if (ent == beacon || EntityManager.IsQueuedForDeletion(ent) || HasComp<MobStateComponent>(ent))
                continue;
            var itemXform = Transform(ent);
            if (itemXform.Anchored || itemXform.ParentUid != beaconParent)
                continue;
            var proto = MetaData(ent).EntityPrototype?.ID;
            if (proto == null)
                continue;
            if (!byProto.TryGetValue(proto, out var list))
            {
                list = new List<EntityUid>();
                byProto[proto] = list;
            }

            list.Add(ent);
        }

        var any = false;
        var invoice = new List<string>();

        var stationList = new List<OxydTradeStationRuntime>(state.Stations.Count);
        foreach (var st in state.Stations.Values)
        {
            if (st.Discovered)
                stationList.Add(st);
        }

        for (var si = stationList.Count - 1; si >= 0; si--)
        {
            var station = stationList[si];
            if (only is { } stationFilter && stationFilter.Station != station.Id)
                continue;

            foreach (var (product, offer) in station.Offers)
            {
                if (offer.AmountRemaining <= 0 || offer.ExpiresAt < _timing.CurTime)
                    continue;
                if (only is { } productFilter && productFilter.Product != product)
                    continue;
                if (!byProto.TryGetValue(product, out var items) || items.Count < offer.AmountRemaining)
                    continue;

                var take = offer.AmountRemaining;
                var price = offer.Price;

                // Credit before deleting: a failed payout must not destroy goods unpaid.
                if (!CreditOfferPayout(payoutAccount, station.Name, price, slaveCut))
                    continue;

                for (var i = 0; i < take; i++)
                {
                    var uid = items[i];
                    invoice.Add(MetaData(uid).EntityName);
                    QueueDel(uid);
                }

                items.RemoveRange(0, take);
                offer.AmountRemaining = 0;
                station.Wealth += price;
                station.Favor = Math.Min(station.Favor + price, station.FavorMax);
                paidTotal += price;
                any = true;
            }
        }

        if (!any)
        {
            error = "No matching offers";
            return false;
        }

        LogEntry("Special Offer", payout.OwnerName, string.Join(", ", invoice), paidTotal);
        return true;
    }

    /// <summary>Pays out one fulfilled offer, applying the Guild cut for slave exports.
    /// Returns false when the money could not be moved (e.g. fund-cap saturation) so the
    /// caller can leave the goods and the offer untouched.</summary>
    private bool CreditOfferPayout(int payoutAccount, string stationName, int price, bool slaveCut)
    {
        if (!slaveCut)
            return _economy.TryAdjust(payoutAccount, price, "Trade offer", stationName);

        var guild = _economy.FindDepartmentAccount(_economy.Config.EmployerGuild);
        var guildCut = (int)MathF.Floor(price * 0.2f);
        var slaveCutAmt = price - guildCut;
        if (guild == null || guild.AccountNumber == payoutAccount)
            return _economy.TryAdjust(payoutAccount, price, "Trade offer", stationName);

        if (!_economy.TryAdjust(guild.AccountNumber, guildCut, "Trade offer Guild cut", stationName))
            return false;

        if (_economy.TryAdjust(payoutAccount, slaveCutAmt, "Trade offer", stationName))
            return true;

        // The seller's adjust failed after the Guild cut landed — reverse it so the
        // cut isn't collected for a sale that didn't pay out.
        _economy.TryAdjust(guild.AccountNumber, -guildCut, "Trade offer Guild cut refund", stationName);
        return false;
    }

    /// <summary>Eris export: everything else lying on the sending beacon is sold at its
    /// appraised price, and the money goes to the account linked to the trade program.</summary>
    public int ExportGoodsNear(EntityUid beacon, float range, int payoutAccount)
    {
        if (!_economy.TryGetAccount(payoutAccount, out var payout) || payout.Suspended)
            return 0;

        var beaconParent = Transform(beacon).ParentUid;
        var paid = 0;
        var toSell = new List<(EntityUid Ent, string Name)>();
        foreach (var ent in _lookup.GetEntitiesInRange(Transform(beacon).Coordinates, range, LookupFlags.Uncontained))
        {
            if (ent == beacon || EntityManager.IsQueuedForDeletion(ent) || HasComp<MobStateComponent>(ent))
                continue;

            var xform = Transform(ent);
            if (xform.Anchored || xform.ParentUid != beaconParent)
                continue;

            var price = (int)Math.Round(_pricing.GetPrice(ent));
            if (price <= 0)
                continue;

            paid += price;
            toSell.Add((ent, MetaData(ent).EntityName));
        }

        if (paid <= 0)
            return 0;

        // Credit before deleting: a failed payout must never destroy goods unpaid.
        if (!_economy.TryAdjust(payoutAccount, paid, "Trade export", "TradeBeacon"))
            return 0;

        var invoice = new List<string>(toSell.Count);
        foreach (var (ent, name) in toSell)
        {
            invoice.Add(name);
            QueueDel(ent);
        }

        LogEntry("Export", payout.OwnerName, string.Join(", ", invoice), paid);
        return paid;
    }

    public void DiscoverStation(string id)
    {
        EnsureSeeded();
        if (EnsureState().Comp.Stations.TryGetValue(id, out var st))
            st.Discovered = true;
    }

    public void RestockTick()
    {
        EnsureSeeded();
        foreach (var st in EnsureState().Comp.Stations.Values)
        {
            if (!st.Discovered)
                continue;

            st.Wealth += st.BaseIncome;
            var unique = Math.Max(1, st.Goods.Count);
            var budget = st.Wealth / unique;
            foreach (var good in st.Goods.Values)
            {
                if (good.Stock >= 20)
                    continue;
                var chance = good.Stock < 5 ? 100 : 15;
                if (_random.Next(1, 101) > chance)
                    continue;
                var unitCost = Math.Max(1, good.Price / 2);
                var add = Math.Clamp(budget / unitCost, 1, 5);
                var cost = add * unitCost;
                if (cost > st.Wealth)
                    continue;
                st.Wealth -= cost;
                good.Stock += add;
            }

            // Refresh exhausted or expired offers from prototype
            if (_protos.TryIndex<OxydTradeStationPrototype>(st.Id, out var proto))
            {
                foreach (var offer in proto.Offers)
                {
                    if (!st.Offers.TryGetValue(offer.Product.Id, out var rt) ||
                        rt.AmountRemaining > 0 && rt.ExpiresAt > _timing.CurTime)
                        continue;
                    rt.AmountRemaining = offer.Amount;
                    rt.AmountOriginal = offer.Amount;
                    rt.Price = offer.Price;
                    rt.ExpiresAt = _timing.CurTime + offer.Duration;
                }
            }
        }
    }

    private void LogEntry(string type, string account, string contents, int paid)
    {
        var state = EnsureState().Comp;
        var prefix = type switch
        {
            "Shipping" => "S",
            "Export" => "E",
            "Special Offer" => "SO",
            "Order" => "O",
            _ => "X",
        };
        state.Logs.Add(new OxydTradeLogRuntime
        {
            Id = $"{state.NextLogId++}-{prefix}",
            Type = type,
            Account = account,
            Contents = contents,
            Paid = paid,
            Time = _timing.CurTime,
        });
        if (state.Logs.Count > 64)
            state.Logs.RemoveRange(0, state.Logs.Count - 64);
    }
}

public sealed class OxydTradeStationRuntime
{
    public string Id = string.Empty;
    public string Name = string.Empty;
    public string Description = string.Empty;
    public bool Discovered;
    public int BaseIncome;
    public int Wealth;
    public int Favor;
    public int FavorMax;
    public Dictionary<string, OxydTradeGoodRuntime> Goods = new();
    public Dictionary<string, OxydTradeOfferRuntime> Offers = new();
}

public sealed class OxydTradeGoodRuntime
{
    public string Product = string.Empty;
    public string Name = string.Empty;
    public string Category = string.Empty;
    public int Price;
    public int Stock;
}

public sealed class OxydTradeOfferRuntime
{
    public string Product = string.Empty;
    public string Name = string.Empty;
    public int Price;
    public int AmountRemaining;
    public int AmountOriginal;
    public TimeSpan ExpiresAt;
}

public sealed class OxydTradeCartLineRuntime
{
    public string StationId = string.Empty;
    public string Product = string.Empty;
    public string Name = string.Empty;
    public int Price;
    public int Amount;

    public OxydTradeCartLineRuntime Clone() => new()
    {
        StationId = StationId,
        Product = Product,
        Name = Name,
        Price = Price,
        Amount = Amount,
    };
}

public sealed class OxydTradeOrderRuntime
{
    public string OrderId = string.Empty;
    public string Reason = string.Empty;
    public int Cost;
    public int Fee;
    public int RequestingAccount;
    public string RequestingName = string.Empty;
    public bool Fulfilled;
    public List<OxydTradeCartLineRuntime> Lines = new();
    public TimeSpan CreatedAt;

    public string ContentsSummary =>
        string.Join(", ", Lines.Select(l => $"{l.Amount}x {l.Name}"));
}

public sealed class OxydTradeLogRuntime
{
    public string Id = string.Empty;
    public string Type = string.Empty;
    public string Account = string.Empty;
    public string Contents = string.Empty;
    public int Paid;
    public TimeSpan Time;
}
