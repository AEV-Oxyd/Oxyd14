using System.Diagnostics.CodeAnalysis;
using Content.Server._Oxyd.Framework.JobsAndSpawning;
using Content.Server.Chat.Systems;
using Content.Shared._Oxyd.Economy;
using Content.Shared.GameTicking;
using Content.Shared.GameTicking.Events;
using Content.Shared.Inventory;
using Content.Shared.PDA;
using Robust.Shared.Map;
using Robust.Shared.Prototypes;
using Robust.Shared.Random;
using Robust.Shared.Timing;

namespace Content.Server._Oxyd.Economy;

/// <summary>
/// Eris-style personal + department money accounts, payday, and job seeding.
/// Completely standalone from base SS14 <c>StationBankAccountComponent</c>; all round accounts
/// live on the singleton <see cref="OxydBankingServerComponent"/> entity.
/// </summary>
public sealed partial class OxydEconomySystem : EntitySystem
{
    [Dependency] private IPrototypeManager _protos = default!;
    [Dependency] private IRobustRandom _random = default!;
    [Dependency] private IGameTiming _timing = default!;
    [Dependency] private InventorySystem _inventory = default!;
    [Dependency] private ChatSystem _chat = default!;

    private static readonly EntProtoId BankingServerProto = "OxydBankingServer";

    /// <summary>PIN brute-force guard: failures are counted per account and per user.
    /// The window is measured from the FIRST failure — 5 inside a minute locks that
    /// side out for a minute.</summary>
    private const int LoginMaxFailures = 5;
    private static readonly TimeSpan LoginFailureWindow = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan LoginLockout = TimeSpan.FromMinutes(1);

    /// <summary>Singleton economy configuration prototype.</summary>
    public OxydEconomyConfigPrototype Config => _protos.Index(OxydEconomyConfigPrototype.DefaultId);

    /// <summary>The round's banking server singleton entity. Spawned at round start or on first use.</summary>
    public Entity<OxydBankingServerComponent> Bank => EnsureBank();

    public IReadOnlyDictionary<int, OxydMoneyAccountData> Accounts => Bank.Comp.Accounts;

    public TimeSpan NextPayday => Bank.Comp.NextPayday;

    public override void Update(float frameTime)
    {
        base.Update(frameTime);
        if (!TrySingle<OxydBankingServerComponent>(out var bank) ||
            TerminatingOrDeleted(bank.Value) ||
            _timing.CurTime < bank.Value.Comp.NextPayday)
        {
            return;
        }

        bank.Value.Comp.NextPayday = _timing.CurTime + GetPaydayInterval(bank.Value.Comp);
        RunPayday();
    }

    public IEnumerable<OxydMoneyAccountData> EnumerateAccounts() => Bank.Comp.Accounts.Values;

    /// <summary>Returns a cached snapshot of all non-suspended accounts for ATM transfer directories.</summary>
    public List<OxydAtmAccountEntry> GetAtmDirectory()
    {
        var comp = Bank.Comp;
        if (!comp.AtmDirectoryDirty)
            return comp.CachedAtmDirectory;

        var list = new List<OxydAtmAccountEntry>(comp.Accounts.Count);
        foreach (var account in comp.Accounts.Values)
        {
            if (account.Suspended)
                continue;

            list.Add(new OxydAtmAccountEntry
            {
                Number = account.AccountNumber,
                Name = string.IsNullOrWhiteSpace(account.OwnerName) ? account.AccountName : account.OwnerName,
            });
        }

        comp.CachedAtmDirectory = list;
        comp.AtmDirectoryDirty = false;
        return list;
    }

    /// <summary>
    /// Resolves a linked bank account number from an ID card, PDA, or a mob's worn ID slot.
    /// Accounts are not attached to mob bodies — only cards/PDAs carry <see cref="OxydBankIdComponent"/>.
    /// </summary>
    public bool TryGetAccountFromItem(EntityUid itemOrUser, out int account)
    {
        account = OxydEconomyConfigPrototype.InvalidAccount;
        if (TryComp<OxydBankIdComponent>(itemOrUser, out var bank) &&
            bank.AccountNumber != OxydEconomyConfigPrototype.InvalidAccount)
        {
            account = bank.AccountNumber;
            return true;
        }

        if (TryComp<PdaComponent>(itemOrUser, out var pda) &&
            pda.ContainedId is { } contained &&
            TryComp<OxydBankIdComponent>(contained, out bank) &&
            bank.AccountNumber != OxydEconomyConfigPrototype.InvalidAccount)
        {
            account = bank.AccountNumber;
            return true;
        }

        if (!_inventory.TryGetSlotEntity(itemOrUser, "id", out var slot))
            return false;

        var card = slot.Value;
        if (TryComp<PdaComponent>(card, out pda) && pda.ContainedId is { } slotCard)
            card = slotCard;

        if (!TryComp<OxydBankIdComponent>(card, out bank) ||
            bank.AccountNumber == OxydEconomyConfigPrototype.InvalidAccount)
        {
            return false;
        }

        account = bank.AccountNumber;
        return true;
    }

    [SubscribeLocalEvent]
    private void OnRoundStarting(RoundStartingEvent ev)
    {
        EnsureBank();
    }

    [SubscribeLocalEvent]
    private void OnRoundCleanup(RoundRestartCleanupEvent ev)
    {
        if (TrySingle<OxydBankingServerComponent>(out var bank) && !TerminatingOrDeleted(bank.Value))
            Del(bank.Value);
    }

    private Entity<OxydBankingServerComponent> EnsureBank()
    {
        if (TrySingle<OxydBankingServerComponent>(out var existing) && !TerminatingOrDeleted(existing.Value))
            return existing.Value;

        var uid = Spawn(BankingServerProto, MapCoordinates.Nullspace);
        return (uid, Comp<OxydBankingServerComponent>(uid));
    }

    private TimeSpan GetPaydayInterval(OxydBankingServerComponent comp)
        => comp.PaydayInterval ?? TimeSpan.FromMinutes(Config.PaydayIntervalMinutes);

    /// <summary>The only place department accounts are opened: when the banking server starts.</summary>
    [SubscribeLocalEvent]
    private void OnBankStartup(Entity<OxydBankingServerComponent> ent, ref ComponentStartup args)
    {
        ent.Comp.NextAccountNumber = ent.Comp.FirstAccountNumber;
        ent.Comp.NextPayday = _timing.CurTime + GetPaydayInterval(ent.Comp);
        ent.Comp.AtmDirectoryDirty = true;

        foreach (var dept in ent.Comp.Departments)
        {
            CreateAccount(ent,
                ownerName: dept.Name ?? $"{dept.Id} Department",
                accountName: dept.Id,
                balance: dept.StartingBalance,
                employer: dept.Employer,
                wage: dept.Wage,
                isDepartment: true,
                departmentId: dept.Id);
        }
    }

    [SubscribeLocalEvent]
    private void OnJobAfterSpawn(JobAfterSpawnEvent ev)
    {
        SetupAccountForJob(ev.spawned, ev.job);
    }

    [SubscribeLocalEvent]
    private void OnEntityTerminating(ref EntityTerminatingEvent ev)
    {
        if (TrySingle<OxydBankingServerComponent>(out var bank) && !TerminatingOrDeleted(bank.Value))
            bank.Value.Comp.PendingPinMessages.Remove(ev.Entity.Owner);
    }

    public OxydMoneyAccountData CreateAccount(
        string ownerName,
        string? accountName,
        int balance,
        string? employer,
        int wage,
        bool isDepartment = false,
        string? departmentId = null)
    {
        return CreateAccount(Bank, ownerName, accountName, balance, employer, wage, isDepartment, departmentId);
    }

    private OxydMoneyAccountData CreateAccount(
        Entity<OxydBankingServerComponent> bank,
        string ownerName,
        string? accountName,
        int balance,
        string? employer,
        int wage,
        bool isDepartment,
        string? departmentId)
    {
        var number = bank.Comp.NextAccountNumber++;
        while (bank.Comp.Accounts.ContainsKey(number))
            number = bank.Comp.NextAccountNumber++;

        var pin = isDepartment ? _random.Next(1111, 111111) : _random.Next(1111, 9999);
        var data = new OxydMoneyAccountData
        {
            AccountNumber = number,
            Pin = pin,
            OwnerName = ownerName,
            AccountName = accountName ?? ownerName,
            Balance = balance,
            Employer = employer,
            Wage = wage,
            WageOriginal = wage,
            IsDepartment = isDepartment,
            DepartmentId = departmentId,
            SecurityLevel = 1,
        };
        bank.Comp.Accounts[number] = data;
        bank.Comp.AtmDirectoryDirty = true;
        LogTransaction(data, "Account creation", balance, "OxydEconomy");
        return data;
    }

    public bool TryGetAccount(int number, [NotNullWhen(true)] out OxydMoneyAccountData? account)
    {
        if (number == OxydEconomyConfigPrototype.InvalidAccount)
        {
            account = null;
            return false;
        }

        return Bank.Comp.Accounts.TryGetValue(number, out account);
    }

    public OxydMoneyAccountData? FindDepartmentAccount(string departmentId)
    {
        foreach (var acc in Bank.Comp.Accounts.Values)
        {
            if (acc.IsDepartment && acc.DepartmentId == departmentId)
                return acc;
        }

        return null;
    }

    private static void LoginFailed(OxydLoginThrottle throttle, TimeSpan now)
    {
        if (now - throttle.FirstFailAt > LoginFailureWindow)
        {
            throttle.Count = 0;
            throttle.FirstFailAt = now;
        }

        throttle.Count++;
        if (throttle.Count >= LoginMaxFailures)
        {
            throttle.LockedUntil = now + LoginLockout;
            throttle.Count = 0;
        }
    }

    public bool TryLogin(int number, int pin, [NotNullWhen(true)] out OxydMoneyAccountData? account, string terminal = "ATM", EntityUid? user = null)
    {
        account = null;
        if (number == OxydEconomyConfigPrototype.InvalidAccount)
            return false;

        var now = _timing.CurTime;
        if (!Bank.Comp.Accounts.TryGetValue(number, out var found) || found.Suspended)
            return false;

        if (now < found.Login.LockedUntil)
            return false;
        if (user is { } u && TryComp<OxydLoginFailuresComponent>(u, out var lf) && now < lf.Throttle.LockedUntil)
            return false;

        if (found.Pin != pin)
        {
            LogTransaction(found, "Failed login", 0, terminal);
            LoginFailed(found.Login, now);
            if (user is { } failedUser)
                LoginFailed(EnsureComp<OxydLoginFailuresComponent>(failedUser).Throttle, now);
            return false;
        }

        found.Login.Count = 0;
        if (user is { } loggedIn)
        {
            var throttle = EnsureComp<OxydLoginFailuresComponent>(loggedIn).Throttle;
            throttle.Count = 0;
            throttle.LockedUntil = TimeSpan.Zero;
        }

        account = found;
        return true;
    }

    public bool TryTransfer(int from, int to, int amount, string purpose, string terminal, [NotNullWhen(false)] out string? error)
    {
        error = null;
        if (amount <= 0)
        {
            error = "Invalid amount";
            return false;
        }

        if (from == to)
        {
            error = "Cannot transfer to the same account";
            return false;
        }

        if (!TryGetAccount(from, out var src) || !TryGetAccount(to, out var dst))
        {
            error = "Unknown account";
            return false;
        }

        if (src.Suspended || dst.Suspended)
        {
            error = "Account suspended";
            return false;
        }

        if (src.Balance < amount)
        {
            error = "Insufficient funds";
            return false;
        }

        src.Balance -= amount;
        dst.Balance += amount;
        LogTransaction(src, purpose, -amount, terminal);
        LogTransaction(dst, purpose, amount, terminal);
        return true;
    }

    public bool TryAdjust(int number, int delta, string purpose, string terminal)
    {
        if (!TryGetAccount(number, out var acc) || acc.Suspended)
            return false;

        if (delta < 0 && acc.Balance < -delta)
            return false;

        acc.Balance += delta;
        LogTransaction(acc, purpose, delta, terminal);
        return true;
    }

    public bool TrySetBalance(int number, int balance)
    {
        if (!TryGetAccount(number, out var acc))
            return false;

        acc.Balance = balance;
        return true;
    }

    public bool TrySetSuspended(int number, bool suspended)
    {
        var bank = Bank.Comp;
        if (number == OxydEconomyConfigPrototype.InvalidAccount ||
            !bank.Accounts.TryGetValue(number, out var acc))
        {
            return false;
        }

        if (acc.Suspended != suspended)
        {
            acc.Suspended = suspended;
            bank.AtmDirectoryDirty = true;
        }

        LogTransaction(acc, suspended ? "Account suspended" : "Account reinstated", 0, "AccountsDB");
        return true;
    }

    /// <summary>Move money from a funding account into an account (Accounts DB funding).</summary>
    public bool TryFundAccount(int account, int fundingAccount, int amount, string terminal, [NotNullWhen(false)] out string? error)
    {
        amount = Math.Clamp(amount, 0, OxydAccountsDbComponent.FundCap);
        if (!TryGetAccount(account, out var target))
        {
            error = "Unknown account";
            return false;
        }

        return TryTransfer(fundingAccount, account, amount, $"Account funding ({target.OwnerName})", terminal, out error);
    }

    /// <summary>Zero a personal account and credit destination account (Eris revoke_payroll).</summary>
    public bool TryRevokePayroll(int number, int destinationAccount, string terminal, [NotNullWhen(false)] out string? error)
    {
        error = null;
        if (!TryGetAccount(number, out var acc) || acc.IsDepartment)
        {
            error = "Invalid account";
            return false;
        }

        if (!TryGetAccount(destinationAccount, out var dst) || dst.Suspended)
        {
            error = "Destination unavailable";
            return false;
        }

        if (destinationAccount == number)
        {
            error = "Destination must be a different account";
            return false;
        }

        var funds = acc.Balance;
        if (funds <= 0)
            return true;

        if (!TryAdjust(destinationAccount, funds, $"Revoke payroll ({acc.OwnerName})", terminal))
        {
            error = "Destination unavailable";
            return false;
        }

        acc.Balance = 0;
        LogTransaction(acc, "Revoke payroll", -funds, terminal);
        return true;
    }

    private void LogTransaction(OxydMoneyAccountData acc, string purpose, int amount, string terminal)
    {
        acc.Transactions.Add(new OxydTransactionData
        {
            TargetName = acc.OwnerName,
            Purpose = purpose,
            Amount = amount,
            SourceTerminal = terminal,
            Time = _timing.CurTime,
        });

        // Cap log size
        if (acc.Transactions.Count > 64)
            acc.Transactions.RemoveRange(0, acc.Transactions.Count - 64);
    }
}
