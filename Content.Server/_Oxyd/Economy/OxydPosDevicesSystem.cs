using Content.Server.Administration;
using Content.Server.Stack;
using Content.Shared._Oxyd.Economy;
using Content.Shared.Examine;
using Content.Shared.Interaction;
using Content.Shared.Interaction.Events;
using Content.Shared.Popups;
using Content.Shared.Stacks;
using Content.Shared.Verbs;
using Robust.Shared.Player;
using Robust.Shared.Prototypes;

namespace Content.Server._Oxyd.Economy;

/// <summary>
/// Cash register, EFTPOS, tip jar — Eris interaction-driven POS against OxydMoneyAccount / OxydCredits.
/// </summary>
public sealed partial class OxydPosDevicesSystem : EntitySystem
{
    [Dependency] private SharedPopupSystem _popup = default!;
    [Dependency] private OxydEconomySystem _economy = default!;
    [Dependency] private StackSystem _stacks = default!;
    [Dependency] private QuickDialogSystem _quickDialog = default!;

    private static readonly ProtoId<StackPrototype> OxydCreditStack = "OxydCredits";

    private int ResolveLinkedAccount(int linked, string departmentId)
    {
        if (linked != OxydEconomyConfigPrototype.InvalidAccount && _economy.TryGetAccount(linked, out _))
            return linked;

        return _economy.FindDepartmentAccount(departmentId)?.AccountNumber ?? OxydEconomyConfigPrototype.InvalidAccount;
    }

    [SubscribeLocalEvent]
    private void OnRegisterHand(Entity<OxydCashRegisterComponent> ent, ref InteractHandEvent args)
    {
        ent.Comp.DrawerOpen = !ent.Comp.DrawerOpen;
        _popup.PopupEntity(ent.Comp.DrawerOpen
                ? $"You open the cash drawer — {ent.Comp.Stored}cr inside."
                : "You close the cash drawer.",
            ent, args.User);
        args.Handled = true;
    }

    [SubscribeLocalEvent]
    private void OnRegisterUsing(Entity<OxydCashRegisterComponent> ent, ref InteractUsingEvent args)
    {
        if (!TryComp(args.Used, out StackComponent? stack) || stack.StackTypeId != OxydCreditStack.Id)
            return;

        if (!ent.Comp.DrawerOpen)
        {
            _popup.PopupEntity("The drawer is closed.", ent, args.User);
            return;
        }

        ent.Comp.Stored += stack.Count;
        _popup.PopupEntity($"You drop {stack.Count}cr into the till.", ent, args.User);
        QueueDel(args.Used);
        args.Handled = true;
    }

    [SubscribeLocalEvent]
    private void OnRegisterExamined(Entity<OxydCashRegisterComponent> ent, ref ExaminedEvent args)
    {
        args.PushMarkup(ent.Comp.DrawerOpen
            ? $"The drawer is open — {ent.Comp.Stored}cr inside."
            : "The drawer is closed.");
        var linked = ResolveLinkedAccount(ent.Comp.LinkedAccountNumber, ent.Comp.DepartmentId);
        if (linked != OxydEconomyConfigPrototype.InvalidAccount)
            args.PushMarkup($"Linked account #{linked} ({ent.Comp.DepartmentId}).");
    }

    [SubscribeLocalEvent]
    private void OnRegisterVerbs(Entity<OxydCashRegisterComponent> ent, ref GetVerbsEvent<AlternativeVerb> args)
    {
        if (!args.CanAccess || !args.CanInteract)
            return;

        var user = args.User;
        args.Verbs.Add(new AlternativeVerb
        {
            Text = "Bank till",
            Act = () => TryBankTill(ent, user),
        });
    }

    /// <summary>Bank till contents into the linked department account. Used by verbs and Toolshed QA.</summary>
    public bool TryBankTill(Entity<OxydCashRegisterComponent> ent, EntityUid user, out string? error)
    {
        error = null;
        if (ent.Comp.Stored <= 0)
        {
            error = "The till is empty.";
            _popup.PopupEntity(error, ent, user);
            return false;
        }

        var acct = ResolveLinkedAccount(ent.Comp.LinkedAccountNumber, ent.Comp.DepartmentId);
        if (acct == OxydEconomyConfigPrototype.InvalidAccount)
        {
            error = "No linked account.";
            _popup.PopupEntity(error, ent, user);
            return false;
        }

        var amount = ent.Comp.Stored;
        if (!_economy.TryAdjust(acct, amount, "Cash register bank", "CashRegister"))
        {
            error = "Could not credit linked account.";
            _popup.PopupEntity(error, ent, user);
            return false;
        }

        ent.Comp.Stored = 0;
        _popup.PopupEntity($"Banked {amount}cr to account #{acct}.", ent, user);
        return true;
    }

    private void TryBankTill(Entity<OxydCashRegisterComponent> ent, EntityUid user)
        => TryBankTill(ent, user, out _);

    /// <summary>Arm EFTPOS charge amount for the next swipe (0 clears the charge).</summary>
    public void ArmEftpos(Entity<OxydEftposComponent> ent, int charge)
    {
        ent.Comp.Charge = Math.Max(0, charge);
        ent.Comp.Charging = ent.Comp.Charge > 0;
    }

    /// <summary>Charge <paramref name="payer"/> account into the EFTPOS linked destination.</summary>
    public bool TryChargeEftpos(Entity<OxydEftposComponent> ent, int payer, out string? error)
    {
        error = null;
        if (!ent.Comp.Charging || ent.Comp.Charge <= 0)
        {
            error = "EFTPOS idle";
            return false;
        }

        var dest = ResolveLinkedAccount(ent.Comp.LinkedAccountNumber, ent.Comp.DepartmentId);
        if (dest == OxydEconomyConfigPrototype.InvalidAccount)
        {
            error = "EFTPOS has no linked account.";
            return false;
        }

        if (!_economy.TryTransfer(payer, dest, ent.Comp.Charge, "EFTPOS charge", "EFTPOS", out error))
            return false;

        ClearCharge(ent);
        return true;
    }

    [SubscribeLocalEvent]
    private void OnEftposUse(Entity<OxydEftposComponent> ent, ref UseInHandEvent args)
    {
        if (!TryComp<ActorComponent>(args.User, out var actor))
            return;

        var user = args.User;
        _quickDialog.OpenDialog<int>(
            actor.PlayerSession,
            "EFTPOS",
            "Charge amount (0 to clear):",
            amount =>
            {
                if (TerminatingOrDeleted(ent))
                    return;

                ArmEftpos(ent, amount);
                _popup.PopupEntity(ent.Comp.Charging
                        ? $"EFTPOS armed — charging {ent.Comp.Charge}cr on next swipe."
                        : "EFTPOS idle.",
                    ent, user);
            });
        args.Handled = true;
    }

    [SubscribeLocalEvent]
    private void OnEftposUsing(Entity<OxydEftposComponent> ent, ref InteractUsingEvent args)
    {
        if (!ent.Comp.Charging || ent.Comp.Charge <= 0)
            return;

        var dest = ResolveLinkedAccount(ent.Comp.LinkedAccountNumber, ent.Comp.DepartmentId);
        if (dest == OxydEconomyConfigPrototype.InvalidAccount)
        {
            _popup.PopupEntity("EFTPOS has no linked account.", ent, args.User);
            return;
        }

        // Pay with cash stack
        if (TryComp(args.Used, out StackComponent? stack) && stack.StackTypeId == OxydCreditStack.Id)
        {
            if (stack.Count < ent.Comp.Charge)
            {
                _popup.PopupEntity($"Insufficient credits — need {ent.Comp.Charge}cr.", ent, args.User);
                return;
            }

            if (!_economy.TryAdjust(dest, ent.Comp.Charge, "EFTPOS charge", "EFTPOS"))
            {
                _popup.PopupEntity("Charge failed — linked account unavailable.", ent, args.User);
                return;
            }

            if (stack.Count == ent.Comp.Charge)
                QueueDel(args.Used);
            else
                _stacks.SetCount(args.Used, stack.Count - ent.Comp.Charge);

            _popup.PopupEntity($"Charged {ent.Comp.Charge}cr.", ent, args.User);
            ClearCharge(ent);
            args.Handled = true;
            return;
        }

        // Pay with ID-linked account (card or PDA). SecurityLevel 0 charges on swipe;
        // otherwise confirm via account PIN so any actor with the card + PIN can pay.
        if (!_economy.TryGetAccountFromItem(args.Used, out var payer) ||
            !_economy.TryGetAccount(payer, out var payerData))
        {
            return;
        }

        if (payerData.SecurityLevel == 0)
        {
            CompleteCardCharge(ent, payer, dest, args.User);
            args.Handled = true;
            return;
        }

        if (!TryComp<ActorComponent>(args.User, out var actor))
            return;

        var expectedCharge = ent.Comp.Charge;
        var user = args.User;
        _quickDialog.OpenDialog<int>(
            actor.PlayerSession,
            "EFTPOS PIN",
            $"Enter PIN for #{payer} ({expectedCharge}cr):",
            pin =>
            {
                if (TerminatingOrDeleted(ent) || !ent.Comp.Charging || ent.Comp.Charge != expectedCharge)
                    return;

                if (!_economy.TryLogin(payer, pin, out _, "EFTPOS", user))
                {
                    _popup.PopupEntity("Invalid PIN.", ent, user);
                    return;
                }

                var currentDest = ResolveLinkedAccount(ent.Comp.LinkedAccountNumber, ent.Comp.DepartmentId);
                if (currentDest == OxydEconomyConfigPrototype.InvalidAccount)
                {
                    _popup.PopupEntity("EFTPOS has no linked account.", ent, user);
                    return;
                }

                CompleteCardCharge(ent, payer, currentDest, user);
            });
        args.Handled = true;
    }

    private void CompleteCardCharge(Entity<OxydEftposComponent> ent, int payer, int dest, EntityUid user)
    {
        var amount = ent.Comp.Charge;
        if (!_economy.TryTransfer(payer, dest, amount, "EFTPOS charge", "EFTPOS", out var err))
        {
            _popup.PopupEntity(err ?? "Charge failed.", ent, user);
            return;
        }

        _popup.PopupEntity($"Charged {amount}cr from account #{payer}.", ent, user);
        ClearCharge(ent);
    }

    private void ClearCharge(Entity<OxydEftposComponent> ent)
    {
        ent.Comp.Charge = 0;
        ent.Comp.Charging = false;
    }

    [SubscribeLocalEvent]
    private void OnEftposExamined(Entity<OxydEftposComponent> ent, ref ExaminedEvent args)
    {
        args.PushMarkup(ent.Comp.Charging
            ? $"Charging {ent.Comp.Charge}cr — swipe credits or ID to pay."
            : "Idle — activate in hand to set a charge.");
    }

    [SubscribeLocalEvent]
    private void OnTipUsing(Entity<OxydTipJarComponent> ent, ref InteractUsingEvent args)
    {
        if (!TryComp(args.Used, out StackComponent? stack) || stack.StackTypeId != OxydCreditStack.Id)
            return;

        ent.Comp.Stored += stack.Count;
        _popup.PopupEntity($"You tip {stack.Count}cr.", ent, args.User);
        QueueDel(args.Used);
        args.Handled = true;
    }

    [SubscribeLocalEvent]
    private void OnTipHand(Entity<OxydTipJarComponent> ent, ref InteractHandEvent args)
    {
        if (ent.Comp.Stored <= 0)
        {
            _popup.PopupEntity("The tip jar is empty.", ent, args.User);
            return;
        }

        var amount = ent.Comp.Stored;
        ent.Comp.Stored = 0;
        _stacks.SpawnAtPosition(amount, OxydCreditStack, Transform(ent).Coordinates);
        _popup.PopupEntity($"You empty {amount}cr from the tip jar.", ent, args.User);
        args.Handled = true;
    }

    [SubscribeLocalEvent]
    private void OnTipExamined(Entity<OxydTipJarComponent> ent, ref ExaminedEvent args)
    {
        args.PushMarkup(ent.Comp.Stored > 0
            ? $"A tip jar with about {ent.Comp.Stored}cr inside."
            : "An empty tip jar.");
    }
}
