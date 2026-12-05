using Content.Shared._Oxyd.Economy;
using Content.Shared.Access.Components;
using Content.Server.Chat.Managers;
using Content.Shared.Chat;
using Content.Shared.GameTicking;
using Robust.Shared.Network;
using Robust.Shared.Player;
using Content.Shared.PDA;
using Content.Shared.Roles;
using Robust.Shared.Prototypes;

namespace Content.Server._Oxyd.Economy;

public sealed partial class OxydEconomySystem
{
    [Dependency] private IChatManager _chatManager = default!;

    /// <summary>Economy settings for jobs without their own entry.</summary>
    private static readonly ProtoId<OxydJobEconomyPrototype> DefaultJobEconomy = "Default";

    public void SetupAccountForJob(EntityUid mob, JobPrototype job)
    {
        if (HasComp<OxydPersonalAccountComponent>(mob))
            return;

        var eco = _protos.TryIndex<OxydJobEconomyPrototype>(job.ID, out var jobEco) ? jobEco : _protos.Index(DefaultJobEconomy);
        if (!eco.AccountAllowed)
            return;

        var employer = eco.Employer;
        var meta = MetaData(mob);
        var account = CreateAccount(
            ownerName: meta.EntityName,
            accountName: meta.EntityName,
            balance: ComputeSpawnBalance(eco),
            employer: employer,
            wage: eco.Wage,
            canMakeAccounts: eco.CanMakeAccounts);
        Bank.Comp.Holders[account.AccountNumber] = mob;

        var personal = EnsureComp<OxydPersonalAccountComponent>(mob);
        personal.AccountNumber = account.AccountNumber;
        personal.Balance = account.Balance;
        personal.OwnerName = account.OwnerName;

        LinkDepartmentAccess(personal, eco);

        Dirty(mob, personal);
        LinkIdCard(mob, account.AccountNumber);

        var msg = $"Account #{account.AccountNumber} PIN {account.Pin}";
        if (personal.DepartmentAccountNumber is { } d)
            msg += $" | Dept #{d} PIN {personal.DepartmentPin}";

        // JobAfterSpawnEvent fires before the player's session attaches to the body,
        // so delivery is deferred to PlayerSpawnCompleteEvent (OnPlayerSpawnComplete).
        personal.PendingPinMessage = msg;
    }

    [SubscribeLocalEvent]
    private void OnPlayerSpawnComplete(PlayerSpawnCompleteEvent args)
    {
        EnsureAccountOwnership(args.Mob, args.Player.UserId, args.JobId);

        if (!TryComp<OxydPersonalAccountComponent>(args.Mob, out var personal) ||
            personal.PendingPinMessage is not { } msg)
            return;

        personal.PendingPinMessage = null;
        _chatManager.ChatMessageToOne(ChatChannel.Server, msg, msg, args.Mob, false, args.Player.Channel);
    }

    /// <summary>Copies the job's department account access onto the personal account component.</summary>
    private void LinkDepartmentAccess(OxydPersonalAccountComponent personal, OxydJobEconomyPrototype eco)
    {
        if (!eco.DepartmentAccountAccess || eco.Employer == null)
            return;

        var dept = FindDepartmentAccount(eco.Employer);
        if (dept == null)
            return;

        personal.DepartmentAccountNumber = dept.AccountNumber;
        personal.DepartmentPin = dept.Pin;
    }

    /// <summary>
    /// Binds the player's money account to their new body. A respawn creates a fresh
    /// account in <see cref="SetupAccountForJob"/> while the previous one stays orphaned
    /// on the dead body — restore the old account (balance, PIN, history) and retire the
    /// fresh spawn grant instead of silently resetting the player. First spawns just
    /// record ownership so later respawns can find the account again.
    /// </summary>
    private void EnsureAccountOwnership(EntityUid mob, NetUserId userId, string? jobId)
    {
        var bank = Bank.Comp;
        var orphan = FindOrphanedAccount(bank, userId, mob);

        if (orphan != null)
        {
            var oldAcc = orphan.Value.Account;
            if (TryComp<OxydPersonalAccountComponent>(mob, out var existing) &&
                existing.AccountNumber != oldAcc.AccountNumber)
            {
                // The fresh account SetupAccountForJob just made is retired — its spawn
                // grant goes with it so respawning can't mint a new balance each time.
                bank.Accounts.Remove(existing.AccountNumber);
                bank.Holders.Remove(existing.AccountNumber);
                bank.AccountOwners.Remove(existing.AccountNumber);
            }

            var personal = EnsureComp<OxydPersonalAccountComponent>(mob);
            personal.AccountNumber = oldAcc.AccountNumber;
            personal.Balance = oldAcc.Balance;
            personal.OwnerName = oldAcc.OwnerName;
            personal.DepartmentAccountNumber = null;
            personal.DepartmentPin = null;

            // Same job-economy resolution as SetupAccountForJob — jobs without their
            // own entry fall back to Default, or relinking would drop department access.
            if (jobId != null &&
                _protos.TryIndex<JobPrototype>(jobId, out var job))
            {
                var eco = _protos.TryIndex<OxydJobEconomyPrototype>(job.ID, out var jobEco)
                    ? jobEco
                    : _protos.Index(DefaultJobEconomy);
                LinkDepartmentAccess(personal, eco);
            }

            Dirty(mob, personal);
            bank.Holders[oldAcc.AccountNumber] = mob;
            LinkIdCard(mob, oldAcc.AccountNumber);

            var msg = $"Account #{oldAcc.AccountNumber} PIN {oldAcc.Pin}";
            if (personal.DepartmentAccountNumber is { } d)
                msg += $" | Dept #{d} PIN {personal.DepartmentPin}";
            personal.PendingPinMessage = msg;
            return;
        }

        if (TryComp<OxydPersonalAccountComponent>(mob, out var held) &&
            bank.Accounts.TryGetValue(held.AccountNumber, out var heldAcc) &&
            !heldAcc.IsDepartment)
        {
            bank.AccountOwners.TryAdd(held.AccountNumber, userId);
        }
    }

    /// <summary>The player's personal account that no live player-controlled body holds.</summary>
    private (int Number, OxydMoneyAccountData Account)? FindOrphanedAccount(
        OxydBankingServerComponent bank, NetUserId userId, EntityUid mob)
    {
        foreach (var (number, acc) in bank.Accounts)
        {
            if (acc.IsDepartment ||
                !bank.AccountOwners.TryGetValue(number, out var owner) ||
                owner != userId)
                continue;

            if (bank.Holders.TryGetValue(number, out var holder) &&
                (holder == mob || (holder.Valid && !Deleted(holder) && HasComp<ActorComponent>(holder))))
                continue;

            return (number, acc);
        }

        return null;
    }

    private int ComputeSpawnBalance(OxydJobEconomyPrototype eco)
    {
        // Eris one_time_payment: initial_balance * rand(14,17)/10 or wage * rand(30,70)/10.
        // Each job can set its own range.
        if (eco.InitialBalance >= 0)
            return (int)Math.Round(eco.InitialBalance * _random.NextFloat(eco.InitialBalanceMultiplier.X, eco.InitialBalanceMultiplier.Y));

        if (eco.Wage <= 0)
            return 0;

        return (int)Math.Round(eco.Wage * _random.NextFloat(eco.WageBalanceMultiplier.X, eco.WageBalanceMultiplier.Y));
    }

    private void LinkIdCard(EntityUid mob, int accountNumber)
    {
        if (!_inventory.TryGetSlotEntity(mob, "id", out var idUid))
            return;

        var cardId = idUid.Value;
        if (TryComp<PdaComponent>(idUid, out var pda) && pda.ContainedId != null)
            cardId = pda.ContainedId.Value;

        if (!HasComp<IdCardComponent>(cardId))
            return;

        var bankId = EnsureComp<OxydBankIdComponent>(cardId);
        bankId.AccountNumber = accountNumber;
        Dirty(cardId, bankId);
    }
}
