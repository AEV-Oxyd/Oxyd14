using Content.Shared._Oxyd.Computers.Programs;
using Content.Shared.Access.Components;
using Content.Shared.Interaction;
using Content.Shared.Interaction.Events;
using Content.Shared.Lock;
using Content.Shared.PDA;
using Content.Shared.PDA.Ringer;
using Content.Shared.UserInterface;
using Content.Shared.Verbs;
using Content.Shared.Wires;
using Robust.Shared.Utility;

namespace Content.Shared._Oxyd.Computers;

/// <summary>
/// Intercepts host machine / PDA activations and relays them into the encapsulated
/// computer entity, keeping machine UI and hardware data isolated inside the child computer.
/// </summary>
public sealed partial class SharedEmbeddedComputerHostSystem : EntitySystem
{
    [Dependency] private EntityQuery<OxydComputerComponent> _computerQuery = default!;

    [SubscribeLocalEvent]
    private void OnActivatableOpenAttempt(Entity<EmbeddedComputerHostComponent> ent, ref ActivatableUIOpenAttemptEvent args)
    {
        // Only intercept primary machine UI openings; let Wires, Storage, Ringer, Store, ResearchClient pass through.
        if (TryComp<ActivatableUIComponent>(ent.Owner, out var act) &&
            act.Key is Enum key &&
            (key.Equals(WiresUiKey.Key) ||
             key.Equals(RingerUiKey.Key) ||
             key.ToString() == "Store" ||
             key.ToString() == "Storage"))
        {
            return;
        }

        args.Cancel();
        if (!args.Silent)
        {
            var ev = new EmbeddedComputerHostActivatedEvent(ent.Owner, args.User);
            RaiseLocalEvent(ent.Owner, ref ev);
        }
    }

    [SubscribeLocalEvent]
    private void OnUseInHand(Entity<EmbeddedComputerHostComponent> ent, ref UseInHandEvent args)
    {
        if (args.Handled)
            return;

        args.Handled = true;
        var ev = new EmbeddedComputerHostActivatedEvent(ent.Owner, args.User);
        RaiseLocalEvent(ent.Owner, ref ev);
    }

    [SubscribeLocalEvent]
    private void OnActivateInWorld(Entity<EmbeddedComputerHostComponent> ent, ref ActivateInWorldEvent args)
    {
        if (args.Handled || !args.Complex)
            return;

        args.Handled = true;
        var ev = new EmbeddedComputerHostActivatedEvent(ent.Owner, args.User);
        RaiseLocalEvent(ent.Owner, ref ev);
    }

    [SubscribeLocalEvent]
    private void AddActivationVerbs(Entity<EmbeddedComputerHostComponent> ent, ref GetVerbsEvent<ActivationVerb> args)
    {
        if (!args.CanAccess || !args.CanInteract)
            return;

        var user = args.User;
        args.Verbs.Add(new ActivationVerb
        {
            Text = Loc.GetString("verb-common-open-ui"),
            Icon = new SpriteSpecifier.Texture(new("/Textures/Interface/VerbIcons/open.svg.192dpi.png")),
            Act = () =>
            {
                var ev = new EmbeddedComputerHostActivatedEvent(ent.Owner, user);
                RaiseLocalEvent(ent.Owner, ref ev);
            }
        });
    }

    [SubscribeLocalEvent]
    private void OnHostInteractUsing(Entity<EmbeddedComputerHostComponent> ent, ref InteractUsingEvent args)
    {
        if (args.Handled || ent.Comp.ComputerEntity is not { } compUid || !_computerQuery.TryComp(compUid, out var comp))
            return;

        // Let PDA / Tablet hosts accept an ID card into their own PdaComponent.IdSlot when empty.
        if (HasComp<IdCardComponent>(args.Used) &&
            TryComp<PdaComponent>(ent.Owner, out var hostPda) &&
            (hostPda.IdSlot.Item ?? hostPda.ContainedId) == null)
        {
            return;
        }

        // ID cards (and card reader modules when WiresPanel is open) are handled by ComputerCardReaderSystem,
        // except on hosts with LockComponent (ToggleOnIdSwipe) where LockSystem enforces card reader hardware.
        var hostUsesLockSwipe = TryComp<LockComponent>(ent.Owner, out var hostLock) && hostLock.ToggleOnIdSwipe;
        var allowItemInteract = !hostUsesLockSwipe ||
                                (TryComp<WiresPanelComponent>(ent.Owner, out var panel) &&
                                 panel.Open &&
                                 !HasComp<IdCardComponent>(args.Used) &&
                                 !HasComp<PdaComponent>(args.Used));

        if (!allowItemInteract && (HasComp<IdCardComponent>(args.Used) || HasComp<PdaComponent>(args.Used)))
        {
            // Defer to LockSystem.OnInteractUsing (which requires an installed card scanner / card slot module).
            return;
        }

        var localArgs = args;
        var itemEv = new ComputerItemInteract(compUid, ent.Owner, localArgs.Used, localArgs.User);
        var pipeline = new InteractionPriorityPipeline();

        // Priority 10: Hardware item interaction (card scanner/slot, module install).
        // Scanner swipes leave StopInteraction = false so PDA probes/tools can still run afterwards.
        pipeline.Register(
            priority: 10,
            shouldDo: () => allowItemInteract,
            doAction: () => RaiseLocalEvent(compUid, ref itemEv),
            stopHere: () => itemEv.StopInteraction);

        // Priority 20: Relay InteractUsing to the computer's active/boot program.
        pipeline.Register(
            priority: 20,
            shouldDo: () => comp.IsBooted && (comp.ActiveProgram ?? comp.BootProgram) is { Valid: true },
            doAction: () =>
            {
                var targetProg = (comp.ActiveProgram ?? comp.BootProgram)!.Value;
                var relayed = new ProgramRelayedEvent<InteractUsingEvent>(compUid, localArgs);
                RaiseLocalEvent(targetProg, ref relayed);
                localArgs = relayed.Args;
            },
            stopHere: () => localArgs.Handled);

        var stopped = pipeline.Execute();
        args = localArgs;
        if (stopped)
            args.Handled = true;
    }

    [SubscribeLocalEvent]
    private void OnHostAfterInteract(Entity<EmbeddedComputerHostComponent> ent, ref AfterInteractEvent args)
    {
        if (args.Handled || ent.Comp.ComputerEntity is not { } compUid || !_computerQuery.TryComp(compUid, out var comp))
            return;

        if (!comp.IsBooted)
            return;

        foreach (var prog in comp.RunningPrograms)
        {
            var relayed = new ProgramRelayedEvent<AfterInteractEvent>(compUid, args);
            RaiseLocalEvent(prog, ref relayed);
            args = relayed.Args;
            if (args.Handled)
                break;
        }
    }
}

[ByRefEvent]
public readonly record struct EmbeddedComputerHostActivatedEvent(EntityUid HostUid, EntityUid User);
