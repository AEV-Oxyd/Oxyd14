using Content.Shared._Oxyd.Xenobiology;
using Content.Shared.Body.Components;
using Content.Shared.Chemistry.EntitySystems;
using Content.Shared.Chemistry.Reagent;
using Content.Shared.FixedPoint;
using Content.Shared.Interaction;
using Content.Shared.Mobs.Systems;
using Content.Shared.Popups;
using Content.Shared.Tools.Components;
using Robust.Shared.Prototypes;

namespace Content.Server._Oxyd.Xenobiology;

/// <summary>
/// Eris xenobiology extract tooling (code/modules/xenobio/): the extractor
/// draws a single specimen core out of a dead slime corpse.
/// </summary>
public sealed partial class OxydSlimeExtractorSystem : EntitySystem
{
    [Dependency] private SharedPopupSystem _popup = default!;
    [Dependency] private MobStateSystem _mobState = default!;
    [Dependency] private SharedSolutionContainerSystem _solutions = default!;

    private static readonly ProtoId<ReagentPrototype> SlimeReagent = "Slime";

    [SubscribeLocalEvent]
    private void OnSlimeExtract(Entity<OxydSlimeExtractorComponent> ent, ref AfterInteractEvent args)
    {
        if (args.Handled || !args.CanReach || args.Target is not { } target)
            return;
        if (!HasComp<ToolRefinableComponent>(target) || !IsSlime(target))
            return;

        args.Handled = true;
        if (!_mobState.IsDead(target))
        {
            _popup.PopupEntity("The specimen must be dead before extracting its core.", ent, args.User);
            return;
        }
        if (HasComp<OxydSlimeExtractedComponent>(target))
        {
            _popup.PopupEntity("This specimen's core has already been extracted.", ent, args.User);
            return;
        }
        if (ent.Comp.Uses <= 0)
        {
            _popup.PopupEntity("The extractor is empty.", ent, args.User);
            return;
        }

        EnsureComp<OxydSlimeExtractedComponent>(target);
        ent.Comp.Uses--;
        Spawn(ent.Comp.CoreProto, Transform(target).Coordinates);
        _popup.PopupEntity($"You draw a specimen core from {Name(target)}.", ent, args.User);
        if (ent.Comp.Uses <= 0)
            QueueDel(ent);
    }

    private bool IsSlime(EntityUid target)
    {
        return _solutions.TryGetSolution(target, BloodstreamComponent.DefaultBloodSolutionName, out _, out var blood) &&
               blood.GetTotalPrototypeQuantity(SlimeReagent) > FixedPoint2.Zero;
    }
}
