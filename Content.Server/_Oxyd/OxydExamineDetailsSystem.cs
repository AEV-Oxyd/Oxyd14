// Eris examine(): ported machines report what they hold — item slots and
// solution contents — instead of a bare name/description. Entities with
// stock ExaminableSolutionComponent or bespoke examine handlers keep their own text.
using System.Linq;
using Content.Shared.Chemistry.Components;
using Content.Shared.Chemistry.Components.SolutionManager;
using Content.Shared.Chemistry.EntitySystems;
using Content.Shared.Chemistry.Reagent;
using Content.Shared.Containers.ItemSlots;
using Content.Shared.Examine;
using Robust.Shared.Prototypes;
using Robust.Shared.Utility;

namespace Content.Server._Oxyd;

public sealed partial class OxydExamineDetailsSystem : EntitySystem
{
    [Dependency] private IPrototypeManager _prototypes = default!;
    [Dependency] private SharedSolutionContainerSystem _solutions = default!;

    [SubscribeLocalEvent]
    private void OnSlotsExamined(Entity<ItemSlotsComponent> ent, ref ExaminedEvent args)
    {
        if (!IsPortedInRange(ent.Owner, ref args))
            return;

        var contents = ent.Comp.Slots.Values
            .Select(s => s.Item)
            .Where(i => i != null)
            .Select(i => FormattedMessage.EscapeText(MetaData(i!.Value).EntityName))
            .ToList();
        if (contents.Count > 0)
            args.PushMarkup(Loc.GetString("oxyd-examine-contains", ("contents", string.Join(", ", contents))));
    }

    [SubscribeLocalEvent]
    private void OnSolutionsExamined(Entity<SolutionManagerComponent> ent, ref ExaminedEvent args)
    {
        if (!IsPortedInRange(ent.Owner, ref args) || HasComp<ExaminableSolutionComponent>(ent.Owner))
            return;

        var contents = new List<string>();
        foreach (var (_, solEnt) in _solutions.EnumerateSolutions((ent.Owner, ent.Comp), includeSelf: false))
        {
            var sol = solEnt.Comp.Solution;
            if (sol.Volume <= 0)
                continue;

            foreach (var c in sol.Contents)
            {
                var name = _prototypes.TryIndex<ReagentPrototype>(c.Reagent.Prototype, out var p)
                    ? p.LocalizedName
                    : (string) c.Reagent.Prototype;
                contents.Add($"{FormattedMessage.EscapeText(name)} ({c.Quantity.Float():0.#}u)");
            }
        }

        if (contents.Count > 0)
            args.PushMarkup(Loc.GetString("oxyd-examine-contains", ("contents", string.Join(", ", contents))));
    }

    private bool IsPortedInRange(EntityUid uid, ref ExaminedEvent args)
    {
        if (!args.IsInDetailsRange)
            return false;

        // Only ported Eris entities — stock SS14 machines have their own text.
        return MetaData(uid).EntityPrototype?.ID?.StartsWith("Oxyd", StringComparison.Ordinal) == true;
    }
}
