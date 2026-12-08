using Content.Shared._Oxyd.AstersGuild;
using Content.Shared.Interaction;
using Content.Shared.Power;
using Content.Shared.Power.EntitySystems;
using Robust.Server.GameObjects;
using Robust.Shared.Random;

namespace Content.Server._Oxyd.AstersGuild;

/// <summary>Eris deep drill. Ore smelting is the stock lathe, not this system.</summary>
public sealed partial class OxydDeepDrillSystem : EntitySystem
{
    [Dependency] private EntityLookupSystem _lookup = default!;
    [Dependency] private AppearanceSystem _appearance = default!;
    [Dependency] private SharedPowerReceiverSystem _power = default!;
    [Dependency] private IRobustRandom _random = default!;

    public override void Update(float frameTime)
    {
        var query = EntityQueryEnumerator<OxydActiveDeepDrillComponent, OxydDeepDrillComponent>();
        while (query.MoveNext(out var uid, out _, out var drill))
        {
            if (!drill.Active || !_power.IsPowered(uid))
            {
                if (!drill.Active)
                    RemCompDeferred<OxydActiveDeepDrillComponent>(uid);
                continue;
            }

            drill.Accum += frameTime;
            if (drill.Accum < drill.OreEvery)
                continue;

            drill.Accum = 0;
            if (drill.Ores.Count == 0 || !RockNearby(uid))
                continue;

            Spawn(_random.Pick(drill.Ores), Transform(uid).Coordinates);
        }
    }

    [SubscribeLocalEvent]
    private void OnDrillInteract(Entity<OxydDeepDrillComponent> ent, ref InteractHandEvent args)
    {
        if (!ent.Comp.Active && !_power.IsPowered(ent.Owner))
            return;

        SetDrillActive(ent.Owner, ent.Comp, !ent.Comp.Active);
        args.Handled = true;
    }

    [SubscribeLocalEvent]
    private void OnPowerChanged(Entity<OxydDeepDrillComponent> ent, ref PowerChangedEvent args)
    {
        if (!args.Powered && ent.Comp.Active)
            SetDrillActive(ent.Owner, ent.Comp, false);
    }

    public int DebugSetDrillRunning(bool running)
    {
        var count = 0;
        var query = EntityQueryEnumerator<OxydDeepDrillComponent>();
        while (query.MoveNext(out var uid, out var drill))
        {
            SetDrillActive(uid, drill, running);
            count++;
        }

        return count;
    }

    private void SetDrillActive(EntityUid uid, OxydDeepDrillComponent drill, bool active)
    {
        drill.Active = active;
        if (active)
            EnsureComp<OxydActiveDeepDrillComponent>(uid);
        else
            RemComp<OxydActiveDeepDrillComponent>(uid);
        _appearance.SetData(uid, OxydGuildVisuals.Working, active);
    }

    private bool RockNearby(EntityUid uid)
    {
        foreach (var ent in _lookup.GetEntitiesInRange(uid, 1.5f))
        {
            if (ent == uid)
                continue;

            if (TryComp(ent, out MetaDataComponent? meta) && meta.EntityPrototype?.ID is { } id &&
                (id.Contains("Rock") || id.Contains("Asteroid")))
                return true;
        }

        return false;
    }
}
