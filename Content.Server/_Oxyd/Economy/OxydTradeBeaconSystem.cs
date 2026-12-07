using System.Diagnostics.CodeAnalysis;
using System.Linq;
using Content.Shared._Oxyd.AstersGuild;
using Content.Shared._Oxyd.Economy;
using Content.Shared.DeviceLinking.Components;
using Content.Shared.DeviceLinking.Events;
using Content.Shared.DeviceLinking.Systems;
using Content.Shared.Interaction;
using Content.Shared.Popups;
using Robust.Server.GameObjects;
using Robust.Shared.Timing;

namespace Content.Server._Oxyd.Economy;

/// <summary>Eris trade beacons — receiving (purchase drop) / sending (offer export).</summary>
public sealed partial class OxydTradeBeaconSystem : EntitySystem
{
    [Dependency] private UserInterfaceSystem _ui = default!;
    [Dependency] private OxydTradeSystem _trade = default!;
    [Dependency] private OxydEconomySystem _economy = default!;
    [Dependency] private SharedPopupSystem _popup = default!;
    [Dependency] private DeviceLinkSystem _deviceLink = default!;
    [Dependency] private IGameTiming _timing = default!;

    [SubscribeLocalEvent]
    private void OnSendOpened(Entity<OxydTradeBeaconSendingComponent> ent, ref BoundUIOpenedEvent args)
        => PushSending(ent);

    [SubscribeLocalEvent]
    private void OnRecvOpened(Entity<OxydTradeBeaconReceivingComponent> ent, ref BoundUIOpenedEvent args)
        => PushReceiving(ent);

    [SubscribeLocalEvent]
    private void OnSendNewLink(Entity<OxydTradeBeaconSendingComponent> ent, ref NewLinkEvent args)
    {
        if (args.Sink != ent.Owner || !TryComp<OxydTradeConsoleComponent>(args.Source, out var console))
            return;

        if (console.Account != OxydEconomyConfigPrototype.InvalidAccount)
            ent.Comp.LinkedAccountNumber = console.Account;
    }

    [SubscribeLocalEvent]
    private void OnRecvNewLink(Entity<OxydTradeBeaconReceivingComponent> ent, ref NewLinkEvent args)
    {
        if (args.Sink != ent.Owner || !TryComp<OxydTradeConsoleComponent>(args.Source, out var console))
            return;

        if (console.Account != OxydEconomyConfigPrototype.InvalidAccount)
            ent.Comp.LinkedAccountNumber = console.Account;
    }

    [SubscribeLocalEvent]
    private void OnSendLink(Entity<OxydTradeBeaconSendingComponent> ent, ref OxydTradeBeaconLinkMessage args)
    {
        if (!TryAuthenticateLink(args.Actor, args.AccountNumber, args.Pin, out var linkErr))
        {
            PushSending(ent, error: linkErr);
            return;
        }

        UnlinkTradeConsoles(ent.Owner);
        ent.Comp.LinkedAccountNumber = args.AccountNumber;
        PushSending(ent, status: $"Linked #{args.AccountNumber}");
    }

    [SubscribeLocalEvent]
    private void OnRecvLink(Entity<OxydTradeBeaconReceivingComponent> ent, ref OxydTradeBeaconLinkMessage args)
    {
        if (!TryAuthenticateLink(args.Actor, args.AccountNumber, args.Pin, out var linkErr))
        {
            PushReceiving(ent, error: linkErr);
            return;
        }

        UnlinkTradeConsoles(ent.Owner);
        ent.Comp.LinkedAccountNumber = args.AccountNumber;
        PushReceiving(ent, status: $"Linked #{args.AccountNumber}");
    }

    [SubscribeLocalEvent]
    private void OnExport(Entity<OxydTradeBeaconSendingComponent> ent, ref OxydTradeBeaconExportMessage args)
    {
        if (ent.Comp.NextExportReady > _timing.CurTime)
        {
            PushSending(ent, error: "Beacon cooling down");
            return;
        }

        ResolvePayout(ent.Owner, ent.Comp.LinkedAccountNumber, out var acct, out var err);
        if (err != null || acct == null)
        {
            PushSending(ent, error: err ?? "Link an account");
            return;
        }

        var slave = !(acct.IsDepartment && acct.DepartmentId == _economy.Config.EmployerGuild);
        var offered = _trade.TryFulfillOffersNear(ent, ent.Comp.Range, acct.AccountNumber, slave, out var offerPaid, out var exportErr);
        var exported = _trade.ExportGoodsNear(ent, ent.Comp.Range, acct.AccountNumber);
        if (!offered && exported == 0)
        {
            PushSending(ent, error: exportErr);
            return;
        }

        var paid = (offered ? offerPaid : 0) + exported;
        ent.Comp.NextExportReady = _timing.CurTime + ent.Comp.Cooldown;
        _popup.PopupEntity($"Exported goods for {paid}cr.", ent, args.Actor);
        PushSending(ent, status: $"Paid {paid}cr");
    }

    [SubscribeLocalEvent]
    private void OnPurchase(Entity<OxydTradeBeaconReceivingComponent> ent, ref OxydTradeBeaconPurchaseMessage args)
    {
        if (string.IsNullOrWhiteSpace(args.OrderId))
        {
            PushReceiving(ent, error: "Order id required");
            return;
        }

        var authorized = GetAuthorizedAccounts(ent.Owner, ent.Comp.LinkedAccountNumber, args.Actor);
        if (!_trade.TryFulfillOrder(args.OrderId, Transform(ent).Coordinates, authorized, out var err))
        {
            PushReceiving(ent, error: err);
            return;
        }

        _popup.PopupEntity($"Order {args.OrderId} delivered.", ent, args.Actor);
        PushReceiving(ent, status: $"Delivered {args.OrderId}");
    }

    [SubscribeLocalEvent]
    private void OnSendInteract(Entity<OxydTradeBeaconSendingComponent> ent, ref InteractUsingEvent args)
    {
        if (!_economy.TryGetAccountFromItem(args.Used, out var accountNumber))
            return;

        if (!_economy.TryGetAccount(accountNumber, out _))
        {
            _popup.PopupEntity("Unknown account.", ent, args.User);
            return;
        }

        var unlinked = UnlinkTradeConsoles(ent.Owner);
        ent.Comp.LinkedAccountNumber = accountNumber;
        var msg = unlinked
            ? $"Unlinked from trade console; linked account #{accountNumber}."
            : $"Linked account #{accountNumber}.";
        _popup.PopupEntity(msg, ent, args.User);
        PushSending(ent, status: $"Linked #{accountNumber}");
        args.Handled = true;
    }

    [SubscribeLocalEvent]
    private void OnRecvInteract(Entity<OxydTradeBeaconReceivingComponent> ent, ref InteractUsingEvent args)
    {
        if (!_economy.TryGetAccountFromItem(args.Used, out var accountNumber))
            return;

        if (!_economy.TryGetAccount(accountNumber, out _))
        {
            _popup.PopupEntity("Unknown account.", ent, args.User);
            return;
        }

        var unlinked = UnlinkTradeConsoles(ent.Owner);
        ent.Comp.LinkedAccountNumber = accountNumber;
        var msg = unlinked
            ? $"Unlinked from trade console; linked account #{accountNumber}."
            : $"Linked account #{accountNumber}.";
        _popup.PopupEntity(msg, ent, args.User);
        PushReceiving(ent, status: $"Linked #{accountNumber}");
        args.Handled = true;
    }

    /// <summary>Updates a beacon's linked account when a device-linked trade console switches accounts.</summary>
    public void SyncLinkedConsoleAccount(EntityUid beacon, int accountNumber)
    {
        if (TryComp<OxydTradeBeaconSendingComponent>(beacon, out var send))
            send.LinkedAccountNumber = accountNumber;

        if (TryComp<OxydTradeBeaconReceivingComponent>(beacon, out var recv))
            recv.LinkedAccountNumber = accountNumber;
    }

    private bool TryAuthenticateLink(EntityUid actor, int accountNumber, int pin, [NotNullWhen(false)] out string? error)
    {
        error = null;
        if (!_economy.TryLogin(accountNumber, pin, out _, "TradeBeacon", actor))
        {
            error = "Invalid account number or PIN";
            return false;
        }

        return true;
    }

    private bool UnlinkTradeConsoles(EntityUid beacon)
    {
        if (!TryComp<DeviceLinkSinkComponent>(beacon, out var sink) || sink.LinkedSources.Count == 0)
            return false;

        var removed = false;
        var sources = sink.LinkedSources.ToArray();
        foreach (var source in sources)
        {
            if (!HasComp<OxydTradeConsoleComponent>(source))
                continue;

            _deviceLink.RemoveSinkFromSource((source, null), (beacon, sink));
            removed = true;
        }

        return removed;
    }

    private int[]? GetAuthorizedAccounts(EntityUid beacon, int linkedAccount, EntityUid actor)
    {
        var accounts = new List<int>();
        if (linkedAccount != OxydEconomyConfigPrototype.InvalidAccount)
            accounts.Add(linkedAccount);

        if (TryComp<DeviceLinkSinkComponent>(beacon, out var sink))
        {
            foreach (var source in sink.LinkedSources)
            {
                if (TryComp<OxydTradeConsoleComponent>(source, out var console) &&
                    console.Account != OxydEconomyConfigPrototype.InvalidAccount &&
                    !accounts.Contains(console.Account))
                {
                    accounts.Add(console.Account);
                }
            }
        }

        if (_economy.TryGetAccountFromItem(actor, out var wornAccount) && !accounts.Contains(wornAccount))
            accounts.Add(wornAccount);

        return accounts.Count == 0 ? null : accounts.ToArray();
    }

    private void ResolvePayout(EntityUid beacon, int linked, out OxydMoneyAccountData? acct, out string? error)
    {
        acct = null;
        error = null;

        if (TryComp<DeviceLinkSinkComponent>(beacon, out var sink))
        {
            foreach (var source in sink.LinkedSources)
            {
                if (TryComp<OxydTradeConsoleComponent>(source, out var console) &&
                    console.Account != OxydEconomyConfigPrototype.InvalidAccount &&
                    _economy.TryGetAccount(console.Account, out acct) &&
                    !acct.Suspended)
                {
                    return;
                }
            }
        }

        if (linked != OxydEconomyConfigPrototype.InvalidAccount && _economy.TryGetAccount(linked, out acct))
            return;

        acct = _economy.FindDepartmentAccount(_economy.Config.EmployerGuild);
        if (acct == null)
            error = "No payout account";
    }

    private void PushSending(Entity<OxydTradeBeaconSendingComponent> ent, string? error = null, string? status = null)
    {
        var ready = ent.Comp.NextExportReady <= _timing.CurTime;
        _ui.SetUiState(ent.Owner, OxydTradeBeaconUiKey.Key, new OxydTradeBeaconUiState
        {
            Sending = true,
            LinkedAccount = ent.Comp.LinkedAccountNumber,
            Ready = ready,
            Error = error,
            Status = status ?? (ready ? "Ready to export" : "Cooling down"),
        });
    }

    private void PushReceiving(Entity<OxydTradeBeaconReceivingComponent> ent, string? error = null, string? status = null)
    {
        var pending = _trade.Orders.Count(o => !o.Fulfilled);
        _ui.SetUiState(ent.Owner, OxydTradeBeaconUiKey.Key, new OxydTradeBeaconUiState
        {
            Sending = false,
            LinkedAccount = ent.Comp.LinkedAccountNumber,
            Ready = true,
            Error = error,
            Status = status ?? $"{pending} open order(s) — enter order id to purchase",
        });
    }
}
