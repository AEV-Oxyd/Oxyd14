using Content.Shared.Mobs.Systems;
using Content.Shared.Popups;
using Content.Shared.Verbs;

namespace Content.Shared._Oxyd.Mobs;

/// <summary>
/// Generalized mob hiding system for antagonists and small mobs (borer, blitzshell, drones, mice, etc.).
/// Adds an innate Hide/Unhide verb and updates <see cref="OxydMobHideVisuals.Hidden"/> appearance data.
/// </summary>
public sealed partial class SharedOxydMobHideSystem : EntitySystem
{
    [Dependency] private SharedAppearanceSystem _appearance = default!;
    [Dependency] private SharedPopupSystem _popup = default!;
    [Dependency] private MobStateSystem _mobState = default!;

    [SubscribeLocalEvent]
    private void OnGetInnateVerbs(Entity<OxydMobHideComponent> ent, ref GetVerbsEvent<InnateVerb> args)
    {
        if (args.User != ent.Owner || _mobState.IsIncapacitated(ent.Owner))
            return;

        var attempt = new OxydMobHideAttemptEvent(!ent.Comp.Hidden);
        RaiseLocalEvent(ent.Owner, ref attempt);
        if (attempt.Cancelled)
            return;

        var category = ent.Comp.VerbCategory is { } catKey
            ? new VerbCategory(Loc.GetString(catKey), null)
            : null;

        args.Verbs.Add(new InnateVerb
        {
            Text = Loc.GetString(ent.Comp.Hidden ? "oxyd-mob-verb-unhide" : "oxyd-mob-verb-hide"),
            Category = category,
            Act = () => TryToggleHide(ent),
        });
    }

    public bool TryToggleHide(Entity<OxydMobHideComponent> ent)
        => TrySetHidden(ent, !ent.Comp.Hidden);

    public bool TrySetHidden(Entity<OxydMobHideComponent> ent, bool hidden, bool showPopup = true)
    {
        if (ent.Comp.Hidden == hidden)
            return true;

        if (_mobState.IsIncapacitated(ent.Owner) && hidden)
            return false;

        var attempt = new OxydMobHideAttemptEvent(hidden);
        RaiseLocalEvent(ent.Owner, ref attempt);
        if (attempt.Cancelled)
            return false;

        ent.Comp.Hidden = hidden;
        Dirty(ent);

        var appearance = EnsureComp<AppearanceComponent>(ent.Owner);
        _appearance.SetData(ent.Owner, OxydMobHideVisuals.Hidden, hidden, appearance);

        if (showPopup)
        {
            _popup.PopupPredicted(
                Loc.GetString(hidden ? "oxyd-mob-hide-on" : "oxyd-mob-hide-off"),
                ent.Owner,
                ent.Owner);
        }

        return true;
    }
}
