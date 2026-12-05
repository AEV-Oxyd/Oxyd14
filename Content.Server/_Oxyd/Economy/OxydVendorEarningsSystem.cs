using Content.Server.Stack;
using Content.Shared._Oxyd.Economy;
using Content.Shared.Access.Components;
using Content.Shared.Access.Systems;
using Content.Shared.Emag.Components;
using Content.Shared.Hands.EntitySystems;
using Content.Shared.Inventory;
using Content.Shared.PDA;
using Content.Shared.Popups;
using Content.Shared.Power.EntitySystems;
using Content.Shared.Stacks;
using Content.Shared.VendingMachines;
using Content.Shared.VendingMachines.Components;
using Robust.Shared.Prototypes;

namespace Content.Server._Oxyd.Economy;

/// <summary>
/// Charges the buyer and credits Club/Service (or linked) account on vend attempt.
/// </summary>
public sealed partial class OxydVendorEarningsSystem : EntitySystem
{
    private static readonly ProtoId<StackPrototype> CreditStack = "Credit";
    private static readonly ProtoId<StackPrototype> OxydCreditStack = "OxydCredits";

    [Dependency] private OxydEconomySystem _economy = default!;
    [Dependency] private SharedPopupSystem _popup = default!;
    [Dependency] private StackSystem _stacks = default!;
    [Dependency] private InventorySystem _inventory = default!;
    [Dependency] private SharedHandsSystem _hands = default!;
    [Dependency] private AccessReaderSystem _accessReader = default!;
    [Dependency] private SharedPowerReceiverSystem _receiver = default!;

    [SubscribeLocalEvent]
    private void OnEjectAttempt(Entity<OxydVendorEarningsComponent> ent, ref VendingMachineEjectAttemptEvent args)
    {
        var price = ent.Comp.GetPrice(args.ItemId);
        var dest = ResolveDest(ent.Comp);
        if (dest == 0)
        {
            if (!ent.Comp.RequirePayment)
                return;

            args.Cancelled = true;
            args.Reason = "Vendor has no earnings account.";
            _popup.PopupEntity(args.Reason, ent, args.User);
            return;
        }

        // The buyer is charged before the earnings account is credited — make sure the
        // destination can actually receive the money first, or the sale vaporizes it.
        if (ent.Comp.RequirePayment &&
            (!_economy.TryGetAccount(dest, out var destAcc) || destAcc.Suspended))
        {
            args.Cancelled = true;
            args.Reason = "Vendor account unavailable.";
            _popup.PopupEntity(args.Reason, ent, args.User);
            return;
        }

        // Only charge when the vend will actually happen — access, stock and the
        // in-progress check all live after this attempt event, so repeat them here.
        if (!VendWillSucceed(ent, args))
            return;

        if (!TryChargeBuyer(args.User, price, out var err))
        {
            if (!ent.Comp.RequirePayment)
                return;

            args.Cancelled = true;
            args.Reason = err ?? "Payment failed.";
            _popup.PopupEntity(args.Reason, ent, args.User);
            return;
        }

        if (!_economy.TryAdjust(dest, price, $"Vendor sale {args.ItemId}", "Vending"))
        {
            RefundBuyer(args.User, price);
            args.Cancelled = true;
            args.Reason = "Vendor account unavailable.";
            _popup.PopupEntity(args.Reason, ent, args.User);
            return;
        }

        _popup.PopupEntity($"Charged {price}cr.", ent, args.User);
    }

    /// <summary>Mirror of the real vend path (AuthorizedVend → TryEjectVendorItem →
    /// GetEntry): in-stock entry for the requested inventory type — including its
    /// fallback to the regular inventory — an eject component present and idle, an
    /// unbroken machine, and the user allowed through the access reader.</summary>
    private bool VendWillSucceed(Entity<OxydVendorEarningsComponent> ent, in VendingMachineEjectAttemptEvent args)
    {
        if (!TryComp<VendingMachineComponent>(ent, out var vend) || vend.Broken || !_receiver.IsPowered(ent.Owner))
            return false;

        // AuthorizedVend returns silently without an eject component — that is a
        // no-vend, so it must be a no-charge here too.
        if (!TryComp<VendingMachineEjectComponent>(ent, out var eject) || eject.Ejecting)
            return false;

        // GetEntry falls back to the regular inventory when the machine lacks the
        // requested inventory type; mirror that or crafted messages vend for free.
        var entry = args.Type switch
        {
            InventoryType.Emagged when HasComp<EmaggedComponent>(ent) => vend.EmaggedInventory.GetValueOrDefault(args.ItemId),
            InventoryType.Contraband when vend.Contraband => vend.ContrabandInventory.GetValueOrDefault(args.ItemId),
            _ => vend.Inventory.GetValueOrDefault(args.ItemId),
        };

        if (entry == null || entry.Amount <= 0)
            return false;

        // Same gate IsAuthorized applies, minus its popup/Deny side effects — the
        // real check runs once inside AuthorizedVend after this attempt.
        if (ent.Owner == args.User)
            return true;

        if (!TryComp<AccessReaderComponent>(ent, out var accessReader))
            return true;

        return _accessReader.IsAllowed(args.User, ent.Owner, accessReader) || HasComp<EmaggedComponent>(ent);
    }

    private int ResolveDest(OxydVendorEarningsComponent comp)
    {
        if (comp.LinkedAccountNumber != 0 && _economy.TryGetAccount(comp.LinkedAccountNumber, out _))
            return comp.LinkedAccountNumber;

        return _economy.FindDepartmentAccount(comp.DepartmentId)?.AccountNumber ?? 0;
    }

    private bool TryChargeBuyer(EntityUid user, int price, out string? error)
    {
        error = null;

        var held = _hands.GetActiveItem(user);
        var holdingCredits = false;
        var heldCount = 0;
        if (held != null &&
            TryComp<StackComponent>(held.Value, out var stack) &&
            (stack.StackTypeId == CreditStack.Id || stack.StackTypeId == OxydCreditStack.Id))
        {
            holdingCredits = true;
            heldCount = stack.Count;
        }

        // A partial credit stack doesn't block paying from the account instead.
        if (holdingCredits && heldCount >= price)
        {
            if (heldCount == price)
                QueueDel(held!.Value);
            else
                _stacks.SetCount(held!.Value, heldCount - price);
            return true;
        }

        if (TryGetPersonalAccount(user, out var acct))
        {
            if (_economy.TryAdjust(acct, -price, "Vendor purchase", "Vending"))
                return true;

            error = "Insufficient account balance.";
            return false;
        }

        error = holdingCredits ? $"Need {price}cr in hand." : "Hold credits or wear a linked ID.";
        return false;
    }

    /// <summary>Best-effort reversal of <see cref="TryChargeBuyer"/> for the rare case the
    /// earnings account rejects the credit after the buyer was already charged.</summary>
    private void RefundBuyer(EntityUid user, int price)
    {
        if (TryGetPersonalAccount(user, out var acct))
        {
            _economy.TryAdjust(acct, price, "Vendor refund", "Vending");
            return;
        }

        _stacks.SpawnAtPosition(price, OxydCreditStack, Transform(user).Coordinates);
    }

    private bool TryGetPersonalAccount(EntityUid user, out int account)
    {
        account = 0;
        if (TryComp<OxydPersonalAccountComponent>(user, out var personal))
        {
            account = personal.AccountNumber;
            return true;
        }

        if (!_inventory.TryGetSlotEntity(user, "id", out var idUid))
            return false;

        var card = idUid.Value;
        if (TryComp<PdaComponent>(idUid, out var pda) && pda.ContainedId != null)
            card = pda.ContainedId.Value;

        if (!TryComp<OxydBankIdComponent>(card, out var bank))
            return false;

        account = bank.AccountNumber;
        return true;
    }
}
