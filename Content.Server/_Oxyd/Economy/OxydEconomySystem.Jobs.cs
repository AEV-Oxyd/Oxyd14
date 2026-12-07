using Content.Server.Chat.Managers;
using Content.Shared._Oxyd.Economy;
using Content.Shared.Access.Components;
using Content.Shared.Chat;
using Content.Shared.GameTicking;
using Content.Shared.PDA;
using Content.Shared.Roles;
using Robust.Shared.Prototypes;

namespace Content.Server._Oxyd.Economy;

public sealed partial class OxydEconomySystem
{
    [Dependency] private IChatManager _chatManager = default!;

    /// <summary>Economy settings for jobs without their own entry.</summary>
    private static readonly ProtoId<OxydJobEconomyPrototype> DefaultJobEconomy = "Default";

    /// <summary>
    /// Creates a fresh personal account on the singleton banking server for each newly spawned mob
    /// and links it to the mob's ID card (never passed across respawns or attached to the mob body).
    /// </summary>
    public void SetupAccountForJob(EntityUid mob, JobPrototype job)
    {
        if (TryGetAccountFromItem(mob, out _))
            return;

        var eco = _protos.TryIndex<OxydJobEconomyPrototype>(job.ID, out var jobEco)
            ? jobEco
            : _protos.Index(DefaultJobEconomy);
        if (!eco.AccountAllowed)
            return;

        var cfg = Config;
        var wage = eco.Wage ?? cfg.WageLabour;
        var employer = eco.Employer ?? cfg.EmployerService;
        var meta = MetaData(mob);
        var account = CreateAccount(
            ownerName: meta.EntityName,
            accountName: meta.EntityName,
            balance: ComputeSpawnBalance(eco, wage),
            employer: employer,
            wage: wage);

        LinkIdCard(mob, account.AccountNumber);

        var msg = $"Account #{account.AccountNumber} PIN {account.Pin}";
        if (eco.DepartmentAccountAccess && FindDepartmentAccount(employer) is { } dept)
            msg += $" | Dept #{dept.AccountNumber} PIN {dept.Pin}";

        // JobAfterSpawnEvent fires before the player's session attaches to the body,
        // so delivery is deferred to PlayerSpawnCompleteEvent (OnPlayerSpawnComplete).
        Bank.Comp.PendingPinMessages[mob] = msg;
    }

    [SubscribeLocalEvent]
    private void OnPlayerSpawnComplete(PlayerSpawnCompleteEvent args)
    {
        if (!TrySingle<OxydBankingServerComponent>(out var bank) ||
            !bank.Value.Comp.PendingPinMessages.Remove(args.Mob, out var msg))
        {
            return;
        }

        _chatManager.ChatMessageToOne(ChatChannel.Server, msg, msg, args.Mob, false, args.Player.Channel);
    }

    private int ComputeSpawnBalance(OxydJobEconomyPrototype eco, int wage)
    {
        // Eris one_time_payment: initial_balance * rand(14,17)/10 or wage * rand(30,70)/10.
        if (eco.InitialBalance >= 0)
            return (int)Math.Round(eco.InitialBalance * _random.NextFloat(eco.InitialBalanceMultiplier.X, eco.InitialBalanceMultiplier.Y));

        if (wage <= 0)
            return 0;

        return (int)Math.Round(wage * _random.NextFloat(eco.WageBalanceMultiplier.X, eco.WageBalanceMultiplier.Y));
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
