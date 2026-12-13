using System.Linq;
using Content.Server.Cargo.Components;
using Content.Shared._Oxyd.Computers;
using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared.Cargo;
using Content.Shared.Cargo.Components;
using Content.Shared.Cargo.Prototypes;
using Content.Shared.Stacks;
using Robust.Shared.Audio;
using Robust.Shared.Prototypes;

namespace Content.Server._Oxyd.Computers.Programs;

public sealed partial class StationAppsSystem
{
    // =========================================================================
    // CARGO ORDERS (/bin/cargo_orders.nte) — BANK ACCOUNT ID + PIN AUTH & WITHDRAWAL
    // =========================================================================

    [SubscribeLocalEvent]
    private void OnCargoOrdersStartup(Entity<CargoOrdersProgramComponent> ent, ref ProgramStartupEvent args)
    {
        UpdateCargoOrdersUi(ent.Owner, args.ComputerUid, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnCargoOrdersActivated(Entity<CargoOrdersProgramComponent> ent, ref ProgramActivatedEvent args)
    {
        UpdateCargoOrdersUi(ent.Owner, args.ComputerUid, ent.Comp);
    }

    private void OnCargoOrdersBuiOpened(Entity<CargoOrdersProgramComponent> ent, ref BoundUIOpenedEvent args)
    {
        if (_programQuery.TryComp(ent.Owner, out var prog) && prog.Computer is { } compUid)
            UpdateCargoOrdersUi(ent.Owner, compUid, ent.Comp);
    }

    private void OnCargoOrdersAction(Entity<CargoOrdersProgramComponent> ent, ref CargoOrdersActionMessage msg)
    {
        if (!_programQuery.TryComp(ent.Owner, out var prog) || prog.Computer is not { } compUid)
            return;

        if (!_computer.CanExecuteProgramAction(ent.Owner, msg.Actor, out var blockReason))
        {
            ent.Comp.StatusMessage = blockReason;
            _computer.SendProgramActionToast(ent.Owner, blockReason, msg.Actor);
            UpdateCargoOrdersUi(ent.Owner, compUid, ent.Comp);
            return;
        }

        if (!_router.HasActiveNetworkCard(compUid) || !_router.IsNetworkConnected(compUid))
        {
            ent.Comp.StatusMessage = "Network offline — active Station Network Router connection required for cargo banking.";
            _computer.SendProgramActionToast(ent.Owner, ent.Comp.StatusMessage, msg.Actor);
            UpdateCargoOrdersUi(ent.Owner, compUid, ent.Comp);
            return;
        }

        ResolveOrEnsureStationBank(compUid, out var stationUid, out var bankComp, out var orderDb);

        switch (msg.Action)
        {
            case CargoOrdersAction.Refresh:
                ent.Comp.StatusMessage = "Synced cargo catalog and bank account ledger.";
                break;

            case CargoOrdersAction.SelectCategory:
                if (!_rateLimit.TryConsume(msg.Actor, ComputerRateLimitSystem.KeyGeneral))
                    return;
                ent.Comp.SelectedCategory = string.IsNullOrWhiteSpace(msg.Category)
                    ? "All"
                    : ComputerRateLimitSystem.Clamp(msg.Category.Trim(), 48);
                break;

            case CargoOrdersAction.AuthenticateBank:
                if (!_rateLimit.TryConsume(msg.Actor, ComputerRateLimitSystem.KeyGeneral))
                    return;
                if (_cargo.TryAuthenticateBankAccount(
                        (stationUid, bankComp),
                        msg.AccountId,
                        msg.Pin,
                        out var matchedAcc,
                        out var resolvedId,
                        out var curBalance))
                {
                    ent.Comp.IsAuthenticated = true;
                    ent.Comp.AuthenticatedAccountId = resolvedId;
                    ent.Comp.AuthenticatedPin = msg.Pin.Trim();
                    ent.Comp.AuthenticatedAccountProto = matchedAcc.Id;
                    ent.Comp.StatusMessage = $"Authenticated bank account {resolvedId} ({matchedAcc.Id}) — Balance: ${curBalance}.";
                    _audio.PlayPvs(new SoundPathSpecifier("/Audio/Machines/id_swipe.ogg"), compUid);
                }
                else
                {
                    ent.Comp.IsAuthenticated = false;
                    ent.Comp.AuthenticatedAccountId = string.Empty;
                    ent.Comp.AuthenticatedPin = string.Empty;
                    ent.Comp.AuthenticatedAccountProto = string.Empty;
                    ent.Comp.StatusMessage = "Bank authentication failed: invalid Bank Account ID or PIN.";
                }
                break;

            case CargoOrdersAction.LogoutBank:
                ent.Comp.IsAuthenticated = false;
                ent.Comp.AuthenticatedAccountId = string.Empty;
                ent.Comp.AuthenticatedPin = string.Empty;
                ent.Comp.AuthenticatedAccountProto = string.Empty;
                ent.Comp.StatusMessage = "Logged out of bank account.";
                break;

            case CargoOrdersAction.QueueOrder:
                if (!_rateLimit.TryConsume(msg.Actor, ComputerRateLimitSystem.KeyEntityAction))
                    return;
                HandleCargoQueueOrder(ent.Comp, compUid, stationUid, bankComp, orderDb, msg);
                break;

            case CargoOrdersAction.PlaceAndPayOrder:
                if (!_rateLimit.TryConsume(msg.Actor, ComputerRateLimitSystem.KeyEntityAction))
                    return;
                HandleCargoPlaceAndPayOrder(ent.Comp, compUid, stationUid, bankComp, orderDb, msg);
                break;

            case CargoOrdersAction.ApproveOrder:
                if (!_rateLimit.TryConsume(msg.Actor, ComputerRateLimitSystem.KeyGeneral))
                    return;
                HandleCargoApproveOrder(ent.Comp, compUid, stationUid, bankComp, orderDb, msg);
                break;

            case CargoOrdersAction.RemoveOrder:
                if (!_rateLimit.TryConsume(msg.Actor, ComputerRateLimitSystem.KeyGeneral))
                    return;
                HandleCargoRemoveOrder(ent.Comp, stationUid, bankComp, orderDb, msg);
                break;

            case CargoOrdersAction.WithdrawCash:
                if (!_rateLimit.TryConsume(msg.Actor, ComputerRateLimitSystem.KeyEntityAction))
                    return;
                HandleCargoWithdrawCash(ent.Comp, compUid, stationUid, bankComp, msg);
                break;
        }

        if (msg.Action != CargoOrdersAction.SelectCategory)
            _computer.SendProgramActionToast(ent.Owner, ent.Comp.StatusMessage, msg.Actor);
        UpdateCargoOrdersUi(ent.Owner, compUid, ent.Comp);
    }

    private bool TryResolveOrderBankAuth(
        CargoOrdersProgramComponent comp,
        EntityUid stationUid,
        StationBankAccountComponent bankComp,
        string? msgAccountId,
        string? msgPin,
        out ProtoId<CargoAccountPrototype> matchedAccount,
        out string resolvedAccountId,
        out string usedPin,
        out int balance)
    {
        var accId = !string.IsNullOrWhiteSpace(msgAccountId) ? msgAccountId.Trim() : comp.AuthenticatedAccountId;
        var pin = !string.IsNullOrWhiteSpace(msgPin) ? msgPin.Trim() : comp.AuthenticatedPin;
        usedPin = pin;

        if (_cargo.TryAuthenticateBankAccount((stationUid, bankComp), accId, pin, out matchedAccount, out resolvedAccountId, out balance))
        {
            comp.IsAuthenticated = true;
            comp.AuthenticatedAccountId = resolvedAccountId;
            comp.AuthenticatedPin = pin;
            comp.AuthenticatedAccountProto = matchedAccount.Id;
            return true;
        }

        return false;
    }

    private void HandleCargoQueueOrder(
        CargoOrdersProgramComponent comp,
        EntityUid compUid,
        EntityUid stationUid,
        StationBankAccountComponent bankComp,
        StationCargoOrderDatabaseComponent orderDb,
        CargoOrdersActionMessage msg)
    {
        if (!_proto.TryIndex<CargoProductPrototype>(msg.ProductId, out var product))
        {
            comp.StatusMessage = "Order failed: Unknown product prototype.";
            return;
        }

        var qty = Math.Clamp(msg.Quantity, 1, 20);
        var requester = ResolveCargoRequester(compUid, msg.Requester, msg.Actor, "Crew");
        var reason = ComputerRateLimitSystem.Clamp(
            !string.IsNullOrWhiteSpace(msg.Reason) ? msg.Reason.Trim() : "Station supply request",
            MaxCargoReasonLength);

        var accountProto = !string.IsNullOrWhiteSpace(comp.AuthenticatedAccountProto)
            ? new ProtoId<CargoAccountPrototype>(comp.AuthenticatedAccountProto)
            : ResolveConsoleDefaultAccount(compUid, bankComp);

        if (!orderDb.Orders.TryGetValue(accountProto, out var list))
        {
            list = new List<CargoOrderData>();
            orderDb.Orders[accountProto] = list;
        }

        if (list.Count >= MaxCargoOrdersPerAccount)
        {
            comp.StatusMessage = $"Order queue full (max {MaxCargoOrdersPerAccount} pending orders per account).";
            return;
        }

        var orderId = ++orderDb.NumOrdersCreated;
        var order = new CargoOrderData(orderId, product.ID, qty, requester, reason, accountProto);
        list.Add(order);
        comp.StatusMessage = $"Queued request #{orderId}: {qty}x {product.Name} (${product.Cost * qty}). Authenticate bank account to approve & withdraw.";
    }

    private void HandleCargoPlaceAndPayOrder(
        CargoOrdersProgramComponent comp,
        EntityUid compUid,
        EntityUid stationUid,
        StationBankAccountComponent bankComp,
        StationCargoOrderDatabaseComponent orderDb,
        CargoOrdersActionMessage msg)
    {
        if (!_proto.TryIndex<CargoProductPrototype>(msg.ProductId, out var product))
        {
            comp.StatusMessage = "Order failed: Unknown product prototype.";
            return;
        }

        if (!TryResolveOrderBankAuth(
                comp,
                stationUid,
                bankComp,
                msg.AccountId,
                msg.Pin,
                out var authAccount,
                out var resolvedAccountId,
                out var usedPin,
                out var curBalance))
        {
            comp.StatusMessage = "Order denied: Valid Bank Account ID and PIN required to authorize & withdraw funds.";
            return;
        }

        if (!orderDb.Orders.TryGetValue(authAccount, out var list))
        {
            list = new List<CargoOrderData>();
            orderDb.Orders[authAccount] = list;
        }

        if (list.Count >= MaxCargoOrdersPerAccount)
        {
            comp.StatusMessage = $"Order queue full (max {MaxCargoOrdersPerAccount} pending orders per account).";
            return;
        }

        var qty = Math.Clamp(msg.Quantity, 1, 20);
        var totalCost = product.Cost * qty;
        if (curBalance < totalCost)
        {
            comp.StatusMessage = $"Insufficient funds in {resolvedAccountId} (Balance: ${curBalance}, Order Cost: ${totalCost}).";
            return;
        }

        if (!_cargo.TryWithdrawFromAuthenticatedAccount(
                (stationUid, bankComp),
                resolvedAccountId,
                usedPin,
                totalCost,
                out _,
                out _,
                out var remainingBalance))
        {
            comp.StatusMessage = "Withdrawal failed during cargo order.";
            return;
        }

        var requester = ResolveCargoRequester(compUid, msg.Requester, msg.Actor, resolvedAccountId);
        var reason = ComputerRateLimitSystem.Clamp(
            !string.IsNullOrWhiteSpace(msg.Reason) ? msg.Reason.Trim() : $"Paid via {resolvedAccountId}",
            MaxCargoReasonLength);

        var orderId = ++orderDb.NumOrdersCreated;
        var order = new CargoOrderData(orderId, product.ID, qty, requester, reason, authAccount)
        {
            Approved = true,
            Approver = $"{requester} [{resolvedAccountId}]",
            ApprovingConsole = GetNetEntity(compUid)
        };
        list.Add(order);

        _audio.PlayPvs(new SoundPathSpecifier("/Audio/Effects/Cargo/ping.ogg"), compUid);
        comp.StatusMessage = $"Order #{orderId} paid & approved: {qty}x {product.Name} (-${totalCost} withdrawn from {resolvedAccountId}, remaining: ${remainingBalance}).";
    }

    private string ResolveCargoRequester(EntityUid compUid, string msgRequester, EntityUid actor, string fallback)
    {
        if (!string.IsNullOrWhiteSpace(msgRequester))
            return ComputerRateLimitSystem.Clamp(msgRequester.Trim(), MaxCargoRequesterLength);

        if (_computerQuery.TryComp(compUid, out var comp))
        {
            if (!string.IsNullOrWhiteSpace(comp.OsAuthUserName))
                return ComputerRateLimitSystem.Clamp(comp.OsAuthUserName.Trim(), MaxCargoRequesterLength);
            if (!string.IsNullOrWhiteSpace(comp.OsAuthLabel))
                return ComputerRateLimitSystem.Clamp(comp.OsAuthLabel.Trim(), MaxCargoRequesterLength);
        }

        var actorName = actor.IsValid() && Exists(actor) ? MetaData(actor).EntityName : fallback;
        return ComputerRateLimitSystem.Clamp(actorName, MaxCargoRequesterLength);
    }

    private void HandleCargoApproveOrder(
        CargoOrdersProgramComponent comp,
        EntityUid compUid,
        EntityUid stationUid,
        StationBankAccountComponent bankComp,
        StationCargoOrderDatabaseComponent orderDb,
        CargoOrdersActionMessage msg)
    {
        if (!TryResolveOrderBankAuth(
                comp,
                stationUid,
                bankComp,
                msg.AccountId,
                msg.Pin,
                out var authAccount,
                out var resolvedAccountId,
                out var usedPin,
                out var curBalance))
        {
            comp.StatusMessage = "Approval denied: Valid Bank Account ID and PIN required to withdraw order funds.";
            return;
        }

        CargoOrderData? targetOrder = null;
        foreach (var list in orderDb.Orders.Values)
        {
            targetOrder = list.FirstOrDefault(o => o.OrderId == msg.OrderId && !o.Approved);
            if (targetOrder != null)
                break;
        }

        if (targetOrder == null || !_proto.TryIndex<CargoProductPrototype>(targetOrder.Product, out var product))
        {
            comp.StatusMessage = "Order not found or already approved.";
            return;
        }

        var totalCost = product.Cost * targetOrder.OrderQuantity;
        if (curBalance < totalCost)
        {
            comp.StatusMessage = $"Insufficient funds in {resolvedAccountId} (Balance: ${curBalance}, Order Cost: ${totalCost}).";
            return;
        }

        if (!_cargo.TryWithdrawFromAuthenticatedAccount(
                (stationUid, bankComp),
                resolvedAccountId,
                usedPin,
                totalCost,
                out _,
                out _,
                out var remainingBalance))
        {
            comp.StatusMessage = "Withdrawal failed during order approval.";
            return;
        }

        var approverName = msg.Actor.IsValid() && Exists(msg.Actor) ? MetaData(msg.Actor).EntityName : resolvedAccountId;
        targetOrder.Account = authAccount;
        targetOrder.Approved = true;
        targetOrder.Approver = $"{approverName} [{resolvedAccountId}]";
        targetOrder.ApprovingConsole = GetNetEntity(compUid);

        _audio.PlayPvs(new SoundPathSpecifier("/Audio/Effects/Cargo/ping.ogg"), compUid);
        comp.StatusMessage = $"Approved order #{targetOrder.OrderId} ({targetOrder.OrderQuantity}x {product.Name}): -${totalCost} withdrawn from {resolvedAccountId} (remaining: ${remainingBalance}).";
    }

    private void HandleCargoRemoveOrder(
        CargoOrdersProgramComponent comp,
        EntityUid stationUid,
        StationBankAccountComponent bankComp,
        StationCargoOrderDatabaseComponent orderDb,
        CargoOrdersActionMessage msg)
    {
        if (!TryResolveOrderBankAuth(
                comp,
                stationUid,
                bankComp,
                msg.AccountId,
                msg.Pin,
                out var authAccount,
                out var resolvedAccountId,
                out _,
                out _))
        {
            comp.StatusMessage = "Removal denied: Authenticate bank account first.";
            return;
        }

        foreach (var list in orderDb.Orders.Values)
        {
            var idx = list.FindIndex(o => o.OrderId == msg.OrderId);
            if (idx >= 0)
            {
                var order = list[idx];
                if (order.Approved && order.Account != authAccount)
                {
                    comp.StatusMessage = $"Removal denied: Approved order #{msg.OrderId} belongs to another account.";
                    return;
                }

                list.RemoveAt(idx);
                if (order.Approved && _proto.TryIndex<CargoProductPrototype>(order.Product, out var prod))
                {
                    var refund = prod.Cost * order.OrderQuantity;
                    _cargo.UpdateBankAccount((stationUid, bankComp), refund, order.Account);
                    comp.StatusMessage = $"Cancelled order #{msg.OrderId} and refunded ${refund} to {resolvedAccountId}.";
                }
                else
                {
                    comp.StatusMessage = $"Removed order #{msg.OrderId}.";
                }
                return;
            }
        }

        comp.StatusMessage = $"Order #{msg.OrderId} not found.";
    }

    private void HandleCargoWithdrawCash(
        CargoOrdersProgramComponent comp,
        EntityUid compUid,
        EntityUid stationUid,
        StationBankAccountComponent bankComp,
        CargoOrdersActionMessage msg)
    {
        var spawnTarget = _computerQuery.TryComp(compUid, out var cComp) && cComp.HostMachine is { } hm ? hm : compUid;
        if (Exists(msg.Actor) && !_interaction.InRangeUnobstructed(msg.Actor, spawnTarget))
        {
            comp.StatusMessage = "Cash withdrawal requires physical presence at the terminal.";
            return;
        }

        if (!TryResolveOrderBankAuth(
                comp,
                stationUid,
                bankComp,
                msg.AccountId,
                msg.Pin,
                out _,
                out var resolvedAccountId,
                out var usedPin,
                out var curBalance))
        {
            comp.StatusMessage = "Withdrawal denied: Valid Bank Account ID and PIN required.";
            return;
        }

        var amount = Math.Clamp(msg.Quantity, 1, MaxCargoWithdrawAmount);
        if (curBalance < amount)
        {
            comp.StatusMessage = $"Insufficient funds in {resolvedAccountId} (Balance: ${curBalance}, Requested: ${amount}).";
            return;
        }

        if (!_cargo.TryWithdrawFromAuthenticatedAccount(
                (stationUid, bankComp),
                resolvedAccountId,
                usedPin,
                amount,
                out _,
                out _,
                out var remainingBalance))
        {
            comp.StatusMessage = "Cash withdrawal failed.";
            return;
        }

        if (_proto.TryIndex<StackPrototype>(CreditStackProto, out var stackProto))
        {
            _stack.SpawnAtPosition(amount, stackProto, Transform(spawnTarget).Coordinates);
        }

        _audio.PlayPvs(new SoundPathSpecifier("/Audio/Effects/Cargo/ping.ogg"), spawnTarget);
        comp.StatusMessage = $"Withdrew ${amount} in cash from {resolvedAccountId} (remaining: ${remainingBalance}).";
    }

    private ProtoId<CargoAccountPrototype> ResolveConsoleDefaultAccount(EntityUid compUid, StationBankAccountComponent bankComp)
    {
        if (_computerQuery.TryComp(compUid, out var cComp) &&
            cComp.HostMachine is { } hostUid &&
            TryComp<CargoOrderConsoleComponent>(hostUid, out var legacyConsole))
        {
            return legacyConsole.Account;
        }

        return bankComp.PrimaryAccount;
    }

    private void ResolveOrEnsureStationBank(
        EntityUid compUid,
        out EntityUid stationUid,
        out StationBankAccountComponent bankComp,
        out StationCargoOrderDatabaseComponent orderDb)
    {
        var anchorUid = _computerQuery.TryComp(compUid, out var cComp) && cComp.HostMachine is { } hm ? hm : compUid;
        var owning = _station.GetOwningStation(anchorUid) ?? _station.GetStationsSet().FirstOrDefault();

        if (owning != EntityUid.Invalid && Exists(owning))
        {
            stationUid = owning;
        }
        else
        {
            // Fallback for test grids without a full Station entity: prefer local grid/map before global lookup
            var xform = Transform(anchorUid);
            if (xform.GridUid is { Valid: true } localGrid && HasComp<StationBankAccountComponent>(localGrid))
            {
                stationUid = localGrid;
            }
            else if (xform.MapUid is { Valid: true } localMap && HasComp<StationBankAccountComponent>(localMap))
            {
                stationUid = localMap;
            }
            else
            {
                var q = EntityQueryEnumerator<StationBankAccountComponent>();
                if (q.MoveNext(out var existingBankUid, out _))
                    stationUid = existingBankUid;
                else
                    stationUid = xform.GridUid ?? xform.MapUid ?? anchorUid;
            }
        }

        bankComp = EnsureComp<StationBankAccountComponent>(stationUid);
        orderDb = EnsureComp<StationCargoOrderDatabaseComponent>(stationUid);
        foreach (var acc in bankComp.Accounts.Keys)
        {
            if (!orderDb.Orders.ContainsKey(acc))
                orderDb.Orders[acc] = new List<CargoOrderData>();
        }
    }

    private void UpdateCargoOrdersUi(EntityUid progUid, EntityUid compUid, CargoOrdersProgramComponent comp)
    {
        if (!_ui.HasUi(progUid, ProgramUiKey.Key) || !_ui.IsUiOpen(progUid, ProgramUiKey.Key))
            return;

        var isOnline = _router.HasActiveNetworkCard(compUid) && _router.IsNetworkConnected(compUid);
        if (!isOnline)
        {
            if (_ui.HasUi(progUid, ProgramUiKey.Key))
            {
                _ui.SetUiState(progUid, ProgramUiKey.Key, new CargoOrdersUiState(
                    false,
                    string.Empty,
                    string.Empty,
                    0,
                    comp.SelectedCategory,
                    "Network offline — active Station Network Router connection required.",
                    new List<string>(),
                    new List<CargoOrderEntryDto>(),
                    isOnline: false));
            }
            return;
        }

        ResolveOrEnsureStationBank(compUid, out var stationUid, out var bankComp, out var orderDb);

        var authBalance = 0;
        var authName = string.Empty;
        if (comp.IsAuthenticated &&
            _cargo.TryAuthenticateBankAccount(
                (stationUid, bankComp),
                comp.AuthenticatedAccountId,
                comp.AuthenticatedPin,
                out var matchedProto,
                out var resolvedId,
                out var bal))
        {
            authBalance = bal;
            comp.AuthenticatedAccountId = resolvedId;
            comp.AuthenticatedAccountProto = matchedProto.Id;
            authName = _proto.TryIndex<CargoAccountPrototype>(matchedProto, out var accProto)
                ? Loc.GetString(accProto.Name)
                : matchedProto.Id;
        }
        else if (comp.IsAuthenticated)
        {
            comp.IsAuthenticated = false;
        }

        var allowedGroups = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "market" };
        if (_computerQuery.TryComp(compUid, out var cComp) &&
            cComp.HostMachine is { } hostUid &&
            TryComp<CargoOrderConsoleComponent>(hostUid, out var legacyConsole))
        {
            foreach (var g in legacyConsole.AllowedGroups)
                allowedGroups.Add(g.Id);
        }

        var orders = new List<CargoOrderEntryDto>();
        foreach (var list in orderDb.Orders.Values)
        {
            foreach (var o in list)
            {
                orders.Add(new CargoOrderEntryDto(
                    o.OrderId,
                    o.Product.Id,
                    o.OrderQuantity,
                    o.Requester,
                    o.Reason,
                    o.Account.Id,
                    o.Approved,
                    o.Approver ?? string.Empty));
            }
        }
        orders.Sort((a, b) => b.OrderId.CompareTo(a.OrderId));

        if (_ui.HasUi(progUid, ProgramUiKey.Key))
        {
            _ui.SetUiState(progUid, ProgramUiKey.Key, new CargoOrdersUiState(
                comp.IsAuthenticated,
                comp.AuthenticatedAccountId,
                authName,
                authBalance,
                comp.SelectedCategory,
                comp.StatusMessage,
                allowedGroups.OrderBy(g => g, StringComparer.OrdinalIgnoreCase).ToList(),
                orders,
                isOnline: true));
        }
    }
}
