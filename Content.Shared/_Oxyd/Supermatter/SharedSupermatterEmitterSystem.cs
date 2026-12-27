using Content.Shared.Database;
using Content.Shared.Examine;
using Content.Shared.Interaction;
using Content.Shared.Lock;
using Content.Shared.Popups;
using Content.Shared.Power.Components;
using Content.Shared.Power.EntitySystems;
using Content.Shared.Verbs;

namespace Content.Shared._Oxyd.Supermatter;

/// <summary>
/// Shared interaction, frequency selection verbs, and examine behavior for <see cref="SupermatterEmitterComponent"/>.
/// </summary>
public abstract partial class SharedSupermatterEmitterSystem : EntitySystem
{
    // 1. EntitySystem dependencies
    [Dependency] protected LockSystem _lock = default!;
    [Dependency] protected PowerStateSystem _powerState = default!;
    [Dependency] protected SharedPopupSystem _popup = default!;

    // 4. Constant values
    private static readonly SupermatterFrequency[] SelectableFrequencies =
    {
        SupermatterFrequency.Purple,
        SupermatterFrequency.Blue,
        SupermatterFrequency.Yellow,
        SupermatterFrequency.Orange,
        SupermatterFrequency.Red,
        SupermatterFrequency.Brown,
    };

    // 7. Methods
    public static Color GetFrequencyColor(SupermatterFrequency frequency)
    {
        return frequency switch
        {
            SupermatterFrequency.Purple => Color.FromHex("#AA44FF"),
            SupermatterFrequency.Blue => Color.FromHex("#3399FF"),
            SupermatterFrequency.Yellow => Color.FromHex("#FFEE44"),
            SupermatterFrequency.Orange => Color.FromHex("#FF8822"),
            SupermatterFrequency.Red => Color.FromHex("#FF3333"),
            SupermatterFrequency.Brown => Color.FromHex("#996633"),
            _ => Color.FromHex("#FFFFFF"),
        };
    }

    protected virtual void OnFrequencyChanged(Entity<SupermatterEmitterComponent> ent)
    {
    }

    [SubscribeLocalEvent]
    private void OnInteractHand(Entity<SupermatterEmitterComponent> ent, ref InteractHandEvent args)
    {
        if (args.Handled)
            return;

        if (_lock.IsLocked(ent.Owner))
        {
            _popup.PopupClient(Loc.GetString("supermatter-emitter-locked"), ent.Owner, args.User);
            return;
        }

        if (!Transform(ent.Owner).Anchored)
        {
            _popup.PopupClient(Loc.GetString("supermatter-emitter-unanchored"), ent.Owner, args.User);
            return;
        }

        if (!TryComp<PowerStateComponent>(ent.Owner, out var powerState))
            return;

        args.Handled = true;
        var nextState = !powerState.IsTurnedOn;
        _powerState.SetWorkingState((ent.Owner, powerState), nextState);
        _popup.PopupClient(
            Loc.GetString(nextState ? "supermatter-emitter-turned-on" : "supermatter-emitter-turned-off"),
            ent.Owner,
            args.User);
    }

    [SubscribeLocalEvent]
    private void OnGetVerbs(Entity<SupermatterEmitterComponent> ent, ref GetVerbsEvent<Verb> args)
    {
        if (!args.CanAccess || !args.CanInteract || !args.CanComplexInteract || args.Hands == null)
            return;

        if (_lock.IsLocked(ent.Owner))
            return;

        var user = args.User;
        foreach (var freq in SelectableFrequencies)
        {
            var freqLocal = freq;
            var freqName = Loc.GetString($"supermatter-frequency-{freqLocal.ToString().ToLowerInvariant()}");
            var verb = new Verb
            {
                Priority = 1,
                Category = VerbCategory.SelectType,
                Text = freqName,
                Disabled = ent.Comp.Frequency == freqLocal,
                Impact = LogImpact.Medium,
                DoContactInteraction = true,
                Act = () =>
                {
                    ent.Comp.Frequency = freqLocal;
                    Dirty(ent);
                    OnFrequencyChanged(ent);
                    _popup.PopupPredicted(
                        Loc.GetString("supermatter-emitter-frequency-set", ("frequency", freqName)),
                        ent.Owner,
                        user);
                },
            };

            args.Verbs.Add(verb);
        }
    }

    [SubscribeLocalEvent]
    private void OnExamined(Entity<SupermatterEmitterComponent> ent, ref ExaminedEvent args)
    {
        var freqName = Loc.GetString($"supermatter-frequency-{ent.Comp.Frequency.ToString().ToLowerInvariant()}");
        args.PushMarkup(Loc.GetString("supermatter-emitter-examine-frequency", ("frequency", freqName)));
    }
}
