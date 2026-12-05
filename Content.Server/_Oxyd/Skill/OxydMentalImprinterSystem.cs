using System.Linq;
using Content.Server._Oxyd.SanityInsightAndResting;
using Content.Shared._Oxyd.Sanity;
using Content.Shared._Oxyd.Skills;
using Content.Shared.Hands.EntitySystems;
using Content.Shared.Interaction;
using Content.Shared.Interaction.Events;
using Content.Shared.Inventory;
using Content.Shared.Mobs.Systems;
using Content.Shared.Popups;
using Content.Shared.UserInterface;
using Content.Shared.Verbs;
using Robust.Server.GameObjects;
using Robust.Shared.Prototypes;

namespace Content.Server._Oxyd.Skill;

/// <summary>
/// Eris mental_imprinter.dm: use the imprinter to pick one of the six skills,
/// gain +5 (or +10 when the base stat is at/below STAT_LEVEL_BASIC) at a
/// heavy sanity toll, and consume the device. Using the item opens the skill
/// picker window (Eris input() dialog); the verb menu remains as a shortcut.
/// Eris gates on a living user with no eye covering; those checks are preserved.
/// </summary>
public sealed partial class OxydMentalImprinterSystem : EntitySystem
{
    [Dependency] private SanitySystem _sanity = default!;
    [Dependency] private SharedSkillSystem _skills = default!;
    [Dependency] private MobStateSystem _mobState = default!;
    [Dependency] private InventorySystem _inventory = default!;
    [Dependency] private SharedPopupSystem _popup = default!;
    [Dependency] private UserInterfaceSystem _ui = default!;
    [Dependency] private SharedHandsSystem _hands = default!;
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private IPrototypeManager _proto = default!;

    [SubscribeLocalEvent]
    private void OnGetVerbs(Entity<OxydMentalImprinterComponent> ent, ref GetVerbsEvent<AlternativeVerb> args)
    {
        if (!args.CanAccess || !args.CanInteract || ent.Comp.Spent)
            return;

        var user = args.User;
        var skills = _proto.EnumeratePrototypes<SkillPrototype>()
            .OrderBy(s => s.name, StringComparer.Ordinal).ToList();
        foreach (var skill in skills)
        {
            args.Verbs.Add(new AlternativeVerb
            {
                Text = $"Imprint: {skill.name}",
                Act = () => Imprint(ent, user, skill.ID),
            });
        }
    }

    /// <summary>Direct imprint for toolshed/QA; same path the verbs take.</summary>
    public void Imprint(Entity<OxydMentalImprinterComponent> ent, EntityUid user, ProtoId<SkillPrototype> skill)
    {
        if (ent.Comp.Spent || TerminatingOrDeleted(ent.Owner))
            return;

        if (!TryComp<MobSkillComponent>(user, out var mobSkills))
        {
            _popup.PopupEntity("Your mind rejects the imprint.", user, user);
            return;
        }
        if (!_mobState.IsAlive(user))
        {
            _popup.PopupEntity("You are in no state to receive an imprint.", user, user);
            return;
        }
        // Eris: no eye covering — the needle must reach the eye itself.
        if (_inventory.TryGetSlotEntity(user, "eyes", out var eyes) && eyes != null)
        {
            _popup.PopupEntity("You can't focus the imprint through eyewear.", user, user);
            return;
        }

        ent.Comp.Spent = true;

        var boosted = mobSkills.skills.TryGetValue(skill, out var stat) && stat[0] <= ent.Comp.LowSkillThreshold;
        var gain = boosted ? ent.Comp.BoostedGain : ent.Comp.NormalGain;
        var sanity = boosted ? ent.Comp.SanityDamage * 0.5f : ent.Comp.SanityDamage;

        _skills.ModifySkill((user, mobSkills), skill, gain);
        if (TryComp<SanityComponent>(user, out var sanityComp))
            _sanity.ApplySanityDelta((user, sanityComp), SanitySource.Mental, -sanity);

        var skillName = _proto.TryIndex<SkillPrototype>(skill, out var proto) ? proto.name : skill.Id;
        _popup.PopupEntity($"The imprinter burns {skillName} into your mind (+{gain}).",
            user, user);
        QueueDel(ent);
    }

    /// <summary>Eris input() picker: using the imprinter opens the skill window.</summary>
    [SubscribeLocalEvent]
    private void OnUseInHand(Entity<OxydMentalImprinterComponent> ent, ref UseInHandEvent args)
    {
        if (args.Handled || ent.Comp.Spent)
            return;
        args.Handled = true;
        OpenPicker(ent, args.User);
    }

    private void OpenPicker(Entity<OxydMentalImprinterComponent> ent, EntityUid user)
    {
        _ui.SetUi(ent.Owner, OxydMentalImprinterUiKey.Key,
            new InterfaceData("OxydMentalImprinterBoundUserInterface", 0f, false));
        _ui.SetUiState(ent.Owner, OxydMentalImprinterUiKey.Key, BuildState(ent, user));
        _ui.OpenUi(ent.Owner, OxydMentalImprinterUiKey.Key, user);
    }

    private OxydMentalImprinterState BuildState(Entity<OxydMentalImprinterComponent> ent, EntityUid user)
    {
        var state = new OxydMentalImprinterState();
        TryComp<MobSkillComponent>(user, out var mobSkills);
        foreach (var skill in _proto.EnumeratePrototypes<SkillPrototype>()
                     .OrderBy(s => s.name, StringComparer.Ordinal))
        {
            var baseValue = mobSkills?.skills.TryGetValue(skill.ID, out var stat) == true ? stat[0] : 0;
            var boosted = baseValue <= ent.Comp.LowSkillThreshold;
            state.Skills.Add(new OxydMentalImprinterSkill
            {
                Id = skill.ID,
                Name = skill.name,
                Base = baseValue,
                Gain = boosted ? ent.Comp.BoostedGain : ent.Comp.NormalGain,
                Boosted = boosted,
            });
        }
        return state;
    }

    [SubscribeLocalEvent]
    private void OnSelectSkill(Entity<OxydMentalImprinterComponent> ent, ref OxydMentalImprinterSelectMessage args)
    {
        var user = args.Actor;
        if (ent.Comp.Spent || TerminatingOrDeleted(ent.Owner))
            return;
        if (!_hands.IsHolding(user, ent.Owner) &&
            !_transform.InRange(user, ent.Owner, SharedInteractionSystem.InteractionRange))
            return;
        if (!_proto.TryIndex<SkillPrototype>(args.SkillId, out var skill))
            return;
        _ui.CloseUi(ent.Owner, OxydMentalImprinterUiKey.Key, user);
        Imprint(ent, user, skill.ID);
    }
}
