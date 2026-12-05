using System.Diagnostics.CodeAnalysis;
using System.Linq;
using Content.Shared._Oxyd.AstersGuild;
using Content.Shared._Oxyd.Economy;
using Content.Shared.DeviceLinking.Components;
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
    [Dependency] private IGameTiming _timing = default!;

    [SubscribeLocalEvent]
    private void OnSendOpened(Entity<OxydTradeBeaconSendingComponent> ent, ref BoundUIOpenedEvent args)
        => PushSending(ent);

    [SubscribeLocalEvent]
    private void OnRecvOpened(Entity<OxydTradeBeaconReceivingComponent> ent, ref BoundUIOpenedEvent args)
        => PushReceiving(ent);

    [SubscribeLocalEvent]
    private void OnSendLink(Entity<OxydTradeBeaconSendingComponent> ent, ref OxydTradeBeaconLinkMessage args)
    {
        if (!TryLinkAccount(ent.Comp.LinkedAccountNumber, args.Actor, args.AccountNumber, out var linkErr))
        {
            PushSending(ent, error: linkErr);
            return;
        }

        ent.Comp.LinkedAccountNumber = args.AccountNumber;
        Dirty(ent);
        PushSending(ent, status: $"Linked #{args.AccountNumber}");
    }

    [SubscribeLocalEvent]
    private void OnRecvLink(Entity<OxydTradeBeaconReceivingComponent> ent, ref OxydTradeBeaconLinkMessage args)
    {
        if (!TryLinkAccount(ent.Comp.LinkedAccountNumber, args.Actor, args.AccountNumber, out var linkErr))
        {
            PushReceiving(ent, error: linkErr);
            return;
        }

        ent.Comp.LinkedAccountNumber = args.AccountNumber;
        Dirty(ent);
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

        var slave = !(acct.IsDepartment && acct.DepartmentId == OxydEconomyConstants.EmployerGuild);
        var offered = _trade.TryFulfillOffersNear(ent, ent.Comp.Range, acct.AccountNumber, slave, out var offerPaid, out var exportErr);
        var exported = _trade.ExportGoodsNear(ent, ent.Comp.Range, acct.AccountNumber);
        if (!offered && exported == 0)
        {
            PushSending(ent, error: exportErr);
            return;
        }

        var paid = (offered ? offerPaid : 0) + exported;
        ent.Comp.NextExportReady = _timing.CurTime + ent.Comp.Cooldown;
        Dirty(ent);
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

        if (!_trade.TryFulfillOrder(args.OrderId, Transform(ent).Coordinates, FulfillerAccounts(args.Actor), out var err))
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
        // Swipe ID with OxydBankId to link
        var card = args.Used;
        if (TryComp<Content.Shared.PDA.PdaComponent>(card, out var pda) && pda.ContainedId != null)
            card = pda.ContainedId.Value;

        if (!TryComp<OxydBankIdComponent>(card, out var bank))
            return;

        if (!TryLinkAccount(ent.Comp.LinkedAccountNumber, args.User, bank.AccountNumber, out var linkErr))
        {
            _popup.PopupEntity(linkErr, ent, args.User);
            return;
        }

        ent.Comp.LinkedAccountNumber = bank.AccountNumber;
        Dirty(ent);
        _popup.PopupEntity($"Linked account #{bank.AccountNumber}.", ent, args.User);
        PushSending(ent, status: $"Linked #{bank.AccountNumber}");
        args.Handled = true;
    }

    /// <summary>Account linking is ownership-checked: the target must be an account the
    /// actor controls, and a beacon already paying out to another account can only be
    /// retargeted by someone who controls that payout — otherwise anyone could hijack
    /// a department beacon's export money.</summary>
    private bool TryLinkAccount(int? current, EntityUid actor, int accountNumber, [NotNullWhen(false)] out string? error)
    {
        error = null;
        if (!_economy.TryGetAccount(accountNumber, out _))
        {
            error = "Unknown account";
            return false;
        }

        if (!ActorControlsAccount(actor, accountNumber))
        {
            error = "Not your account";
            return false;
        }

        // null/0 means unset; a beacon already paying another account can only be
        // retargeted by someone who controls that payout.
        if (current is > 0 && current != accountNumber && !ActorControlsAccount(actor, current.Value))
        {
            error = "Beacon already pays another account";
            return false;
        }

        return true;
    }

    private bool ActorControlsAccount(EntityUid actor, int accountNumber)
    {
        var accounts = FulfillerAccounts(actor);
        return accounts != null && accounts.Contains(accountNumber);
    }

    private void ResolvePayout(EntityUid beacon, int? linked, out OxydMoneyAccountData? acct, out string? error)
    {
        acct = null;
        error = null;

        // Eris pallet/beacon sales pay the account linked to the device-linked trade console program first.
        if (TryComp<DeviceLinkSinkComponent>(beacon, out var sink))
        {
            foreach (var source in sink.LinkedSources)
            {
                if (TryComp<OxydTradeConsoleComponent>(source, out var console) &&
                    console.Account is { } consoleAcct &&
                    _economy.TryGetAccount(consoleAcct, out acct) &&
                    !acct.Suspended)
                    return;
            }
        }

        if (linked is { } num && _economy.TryGetAccount(num, out acct))
            return;

        acct = _economy.FindDepartmentAccount(OxydEconomyConstants.EmployerGuild);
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

    /// <summary>Every account the fulfiller controls — personal plus department —
    /// so the trade system can check order ownership before delivering.</summary>
    private int[]? FulfillerAccounts(EntityUid actor)
    {
        var accounts = new List<int>();
        if (TryComp<OxydPersonalAccountComponent>(actor, out var personal))
        {
            accounts.Add(personal.AccountNumber);
            if (personal.DepartmentAccountNumber is { } dept)
                accounts.Add(dept);
        }

        if (accounts.Count == 0 && TryComp<OxydBankIdComponent>(actor, out var bankId))
            accounts.Add(bankId.AccountNumber);

        return accounts.Count == 0 ? null : accounts.ToArray();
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
