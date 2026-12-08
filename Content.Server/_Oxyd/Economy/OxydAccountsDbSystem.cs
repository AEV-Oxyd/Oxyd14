using System.Linq;
using Content.Shared._Oxyd.Economy;
using Content.Shared.Access.Components;
using Content.Shared.Access.Systems;
using Robust.Server.GameObjects;

namespace Content.Server._Oxyd.Economy;

/// <summary>Eris Accounts uplink terminal (HoP) against <see cref="OxydEconomySystem"/>.</summary>
public sealed partial class OxydAccountsDbSystem : EntitySystem
{
    [Dependency] private UserInterfaceSystem _ui = default!;
    [Dependency] private OxydEconomySystem _economy = default!;
    [Dependency] private AccessReaderSystem _access = default!;

    [SubscribeLocalEvent]
    private void OnOpened(Entity<OxydAccountsDbComponent> ent, ref BoundUIOpenedEvent args)
    {
        PushState(ent, args.Actor);
    }

    [SubscribeLocalEvent]
    private void OnSelect(Entity<OxydAccountsDbComponent> ent, ref OxydAccountsDbSelectMessage args)
    {
        if (!HasAccess(ent, args.Actor))
        {
            PushState(ent, args.Actor, error: "Access denied");
            return;
        }

        ent.Comp.DetailAccount = args.AccountNumber;
        ent.Comp.Creating = false;
        PushState(ent, args.Actor);
    }

    [SubscribeLocalEvent]
    private void OnBack(Entity<OxydAccountsDbComponent> ent, ref OxydAccountsDbBackMessage args)
    {
        ent.Comp.DetailAccount = OxydEconomyConfigPrototype.InvalidAccount;
        ent.Comp.Creating = false;
        PushState(ent, args.Actor);
    }

    [SubscribeLocalEvent]
    private void OnBeginCreate(Entity<OxydAccountsDbComponent> ent, ref OxydAccountsDbBeginCreateMessage args)
    {
        if (!HasAccess(ent, args.Actor))
        {
            PushState(ent, args.Actor, error: "Access denied");
            return;
        }

        ent.Comp.Creating = true;
        ent.Comp.DetailAccount = OxydEconomyConfigPrototype.InvalidAccount;
        PushState(ent, args.Actor);
    }

    [SubscribeLocalEvent]
    private void OnCreate(Entity<OxydAccountsDbComponent> ent, ref OxydAccountsDbCreateMessage args)
    {
        if (!HasAccess(ent, args.Actor))
        {
            PushState(ent, args.Actor, error: "Access denied");
            return;
        }

        var name = args.OwnerName.Trim();
        if (string.IsNullOrWhiteSpace(name) || name.Length > 64)
        {
            PushState(ent, args.Actor, error: "Invalid holder name");
            return;
        }

        var cfg = _economy.Config;
        // Eris opens accounts empty; money is added afterwards from an authenticated funding account.
        var acc = _economy.CreateAccount(name, name, 0, cfg.EmployerService, cfg.WageNone);
        ent.Comp.Creating = false;
        ent.Comp.DetailAccount = acc.AccountNumber;
        PushState(ent, args.Actor, status: $"Created #{acc.AccountNumber} PIN {acc.Pin}");
    }

    [SubscribeLocalEvent]
    private void OnSetFundingAccount(Entity<OxydAccountsDbComponent> ent, ref OxydAccountsDbSetFundingAccountMessage args)
    {
        if (!HasAccess(ent, args.Actor))
        {
            PushState(ent, args.Actor, error: "Access denied");
            return;
        }

        // Setting the funding account requires valid credentials (number + PIN) for that account.
        if (!_economy.TryLogin(args.AccountNumber, args.Pin, out var acc, "AccountsDB", args.Actor))
        {
            PushState(ent, args.Actor, error: "Invalid account number or PIN");
            return;
        }

        ent.Comp.FundingAccount = acc.AccountNumber;
        PushState(ent, args.Actor, status: $"Funding from #{acc.AccountNumber}");
    }

    [SubscribeLocalEvent]
    private void OnFund(Entity<OxydAccountsDbComponent> ent, ref OxydAccountsDbFundMessage args)
    {
        var num = ent.Comp.DetailAccount;
        if (!HasAccess(ent, args.Actor) || num == OxydEconomyConfigPrototype.InvalidAccount)
        {
            PushState(ent, args.Actor, error: "Access denied");
            return;
        }

        if (FundingAccount(ent) is not { } funder)
        {
            PushState(ent, args.Actor, error: "Authenticate a funding account first");
            return;
        }

        if (!_economy.TryFundAccount(num, funder.AccountNumber, args.Amount, "AccountsDB", out var err))
        {
            PushState(ent, args.Actor, error: err);
            return;
        }

        PushState(ent, args.Actor, status: $"Funded {args.Amount}cr from #{funder.AccountNumber}");
    }

    [SubscribeLocalEvent]
    private void OnToggleSuspend(Entity<OxydAccountsDbComponent> ent, ref OxydAccountsDbToggleSuspendMessage args)
    {
        var num = ent.Comp.DetailAccount;
        if (!HasAccess(ent, args.Actor) || num == OxydEconomyConfigPrototype.InvalidAccount)
        {
            PushState(ent, args.Actor, error: "Access denied");
            return;
        }

        if (!_economy.TryGetAccount(num, out var acc))
        {
            PushState(ent, args.Actor, error: "Unknown account");
            return;
        }

        _economy.TrySetSuspended(num, !acc.Suspended);
        PushState(ent, args.Actor, status: acc.Suspended ? "Suspended" : "Active");
    }

    [SubscribeLocalEvent]
    private void OnRevoke(Entity<OxydAccountsDbComponent> ent, ref OxydAccountsDbRevokePayrollMessage args)
    {
        var num = ent.Comp.DetailAccount;
        if (!HasAccess(ent, args.Actor) || num == OxydEconomyConfigPrototype.InvalidAccount)
        {
            PushState(ent, args.Actor, error: "Access denied");
            return;
        }

        var dest = FundingAccount(ent) ?? _economy.FindDepartmentAccount(_economy.Config.EmployerCargo);
        if (dest == null)
        {
            PushState(ent, args.Actor, error: "Set a destination funding account");
            return;
        }

        if (!_economy.TryRevokePayroll(num, dest.AccountNumber, "AccountsDB", out var err))
        {
            PushState(ent, args.Actor, error: err ?? "Revoke failed");
            return;
        }

        PushState(ent, args.Actor, status: "Payroll revoked");
    }

    /// <summary>The PIN-authenticated funding account, or null if none has been configured.</summary>
    private OxydMoneyAccountData? FundingAccount(Entity<OxydAccountsDbComponent> ent)
    {
        var number = ent.Comp.FundingAccount;
        return number != OxydEconomyConfigPrototype.InvalidAccount && _economy.TryGetAccount(number, out var chosen)
            ? chosen
            : null;
    }

    private bool HasAccess(EntityUid console, EntityUid user)
    {
        // No AccessReader -> open for debug/QA spawns. With reader -> HoP/Captain gate.
        if (!HasComp<AccessReaderComponent>(console))
            return true;

        return _access.IsAllowed(user, console);
    }

    /// <summary>Pushes a per-actor state to every viewer: balances and account details
    /// only go to actors who pass <see cref="HasAccess"/>, and error/status text only to
    /// the actor whose action produced it.</summary>
    private void PushState(Entity<OxydAccountsDbComponent> ent, EntityUid user, string? error = null, string? status = null)
    {
        foreach (var actor in _ui.GetActors(ent.Owner, OxydAccountsDbUiKey.Key))
        {
            var hasAccess = HasAccess(ent, actor);
            var state = new OxydAccountsDbUiState
            {
                HasAccess = hasAccess,
                Creating = ent.Comp.Creating,
                Error = actor == user ? error : null,
                Status = actor == user ? status : null,
            };

            if (hasAccess)
            {
                state.Accounts = _economy.EnumerateAccounts()
                    .OrderBy(a => a.AccountNumber)
                    .Select(a => new OxydAccountsDbAccountSummary
                    {
                        AccountNumber = a.AccountNumber,
                        OwnerName = a.OwnerName,
                        Balance = a.Balance,
                        Suspended = a.Suspended,
                        IsDepartment = a.IsDepartment,
                    })
                    .ToList();

                if (FundingAccount(ent) is { } funding)
                {
                    state.FundingAccount = funding.AccountNumber;
                    state.FundingName = funding.OwnerName;
                }

                var num = ent.Comp.DetailAccount;
                if (num != OxydEconomyConfigPrototype.InvalidAccount && _economy.TryGetAccount(num, out var detail))
                {
                    state.DetailAccount = detail.AccountNumber;
                    state.DetailOwner = detail.OwnerName;
                    state.DetailBalance = detail.Balance;
                    state.DetailSuspended = detail.Suspended;
                    state.DetailWage = detail.Wage;
                    state.DetailEmployer = detail.Employer;
                    state.Transactions = detail.Transactions.TakeLast(24).Reverse().ToList();
                }
            }

            _ui.ServerSendUiMessage(ent.Owner, OxydAccountsDbUiKey.Key,
                new OxydAccountsDbStateMessage { State = state }, actor);
        }
    }
}
