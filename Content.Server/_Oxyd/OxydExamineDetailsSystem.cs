// Eris examine(): ported machines report what they hold — item slots and
// solution contents — instead of a bare name/description. Entities with their
// own dedicated ExaminedEvent handlers (cash register, chem processor, IV drip,
// organ surgery) keep their bespoke text; this only adds the generic
// "It contains:" layer underneath.
using System.Linq;
using Content.Shared.Chemistry.Components.SolutionManager;
using Content.Shared.Chemistry.Reagent;
using Content.Shared.Containers.ItemSlots;
using Content.Shared.Examine;
using Robust.Shared.Prototypes;

namespace Content.Server._Oxyd;

public sealed partial class OxydExamineDetailsSystem : EntitySystem
{
    [Dependency] private IPrototypeManager _prototypes = default!;

    public override void Initialize()
    {
        base.Initialize();
        SubscribeLocalEvent<ItemSlotsComponent, ExaminedEvent>(OnSlotsExamined);
        SubscribeLocalEvent<SolutionContainerManagerComponent, ExaminedEvent>(OnSolutionsExamined);
    }

    private void OnSlotsExamined(Entity<ItemSlotsComponent> ent, ref ExaminedEvent args)
    {
        if (!IsPortedInRange(ent.Owner, ref args))
            return;

        var contents = ent.Comp.Slots.Values
            .Select(s => s.Item)
            .Where(i => i != null)
            .Select(i => MetaData(i!.Value).EntityName)
            .ToList();
        if (contents.Count > 0)
            args.PushMarkup($"It contains: {string.Join(", ", contents)}.");
    }

    private void OnSolutionsExamined(Entity<SolutionContainerManagerComponent> ent, ref ExaminedEvent args)
    {
        if (!IsPortedInRange(ent.Owner, ref args) || ent.Comp.Solutions == null)
            return;

        var contents = ent.Comp.Solutions.Values
            .Where(s => s.Volume > 0)
            .SelectMany(s => s.Contents)
            .Select(c => $"{(_prototypes.TryIndex<ReagentPrototype>(c.Reagent.Prototype, out var p) ? p.LocalizedName : c.Reagent.Prototype)} ({c.Quantity.Float():0.#}u)")
            .ToList();
        if (contents.Count > 0)
            args.PushMarkup($"It contains: {string.Join(", ", contents)}.");
    }

    private bool IsPortedInRange(EntityUid uid, ref ExaminedEvent args)
    {
        if (!args.IsInDetailsRange)
            return false;

        // Only ported Eris entities — stock SS14 machines have their own text.
        return MetaData(uid).EntityPrototype?.ID?.StartsWith("Oxyd") == true;
    }
}
