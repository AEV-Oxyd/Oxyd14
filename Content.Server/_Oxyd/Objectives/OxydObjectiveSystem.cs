using Content.Server._Oxyd.Framework.Objectives;
using Content.Shared._Oxyd.Framework.Objectives;
using Content.Shared._Oxyd.Objectives;
using Content.Shared.Body.Events;
using Content.Shared.Nutrition.EntitySystems;
using Content.Shared.Objectives.Components;

namespace Content.Server._Oxyd.Objectives;

/// <summary>
/// Tracks progress for Oxyd flavor-tasting and reagent-metabolizing objectives and notifies
/// <see cref="OxydObjectiveMonitorSystem"/> on each change.
/// </summary>
public sealed partial class OxydObjectiveSystem : EntitySystem
{
    [Dependency] private OxydObjectiveMonitorSystem _monitor = default!;

    private EntityQuery<ObjectiveEventOnCompleteComponent> _activeMonitorQuery;

    public override void Initialize()
    {
        base.Initialize();
        _activeMonitorQuery = GetEntityQuery<ObjectiveEventOnCompleteComponent>();
    }

    [SubscribeLocalEvent]
    private void MetabolizeReagentGetProgress(Entity<MetabolizeReagentObjectiveComponent> ent, ref ObjectiveGetProgressEvent args)
    {
        args.Progress = ent.Comp.metabolizeTimes <= 0
            ? 1f
            : Math.Clamp((float)ent.Comp.metabolized / ent.Comp.metabolizeTimes, 0f, 1f);
    }

    [SubscribeLocalEvent]
    private void AfterAssignMetabolize(Entity<MetabolizeReagentObjectiveComponent> ent, ref ObjectiveAfterAssignEvent args)
    {
        if (args.Mind.CurrentEntity is EntityUid valid && !TerminatingOrDeleted(valid))
        {
            ent.Comp.TrackedEntity = valid;
            var tracker = EnsureComp<MetabolizeReagentObjectiveTrackerComponent>(valid);
            if (!tracker.origin.Contains(ent))
                tracker.origin.Add(ent);
        }
    }

    [SubscribeLocalEvent]
    private void OnMetabolizeObjectiveShutdown(Entity<MetabolizeReagentObjectiveComponent> ent, ref ComponentShutdown args)
    {
        if (ent.Comp.TrackedEntity is not { } tracked ||
            TerminatingOrDeleted(tracked) ||
            !TryComp<MetabolizeReagentObjectiveTrackerComponent>(tracked, out var tracker))
            return;

        tracker.origin.RemoveAll(x => x.Owner == ent.Owner || TerminatingOrDeleted(x.Owner) || EntityManager.IsQueuedForDeletion(x.Owner));
        if (tracker.origin.Count == 0)
            RemCompDeferred<MetabolizeReagentObjectiveTrackerComponent>(tracked);
    }

    [SubscribeLocalEvent]
    private void MetabolizeObjectiveHandle(Entity<MetabolizeReagentObjectiveTrackerComponent> ent, ref ReagentMetabolizedEvent args)
    {
        for (var i = ent.Comp.origin.Count - 1; i >= 0; i--)
        {
            var target = ent.Comp.origin[i];
            if (IsObjectiveInactive(target.Owner))
            {
                ent.Comp.origin.RemoveAt(i);
                continue;
            }

            if (target.Comp.reagents.Contains(args.Reagent))
            {
                target.Comp.metabolized++;
                _monitor.NotifyProgressChanged(target.Owner);

                if (IsObjectiveInactive(target.Owner))
                {
                    ent.Comp.origin.RemoveAt(i);
                }
            }
        }

        if (ent.Comp.origin.Count == 0)
            RemCompDeferred<MetabolizeReagentObjectiveTrackerComponent>(ent);
    }

    [SubscribeLocalEvent]
    private void OnRequestProgressFlavor(Entity<ExperienceFlavourObjectiveComponent> ent, ref ObjectiveGetProgressEvent args)
    {
        args.Progress = ent.Comp.timesToExperience <= 0
            ? 1f
            : Math.Clamp((float)ent.Comp.experienced / ent.Comp.timesToExperience, 0f, 1f);
    }

    [SubscribeLocalEvent]
    private void OnFlavorIngest(Entity<ExperienceFlavourObjectiveTrackerComponent> ent, ref FlavorProfileModificationEvent ev)
    {
        if (ev.User != ent.Owner)
            return;

        for (var i = ent.Comp.origin.Count - 1; i >= 0; i--)
        {
            var target = ent.Comp.origin[i];
            if (IsObjectiveInactive(target.Owner))
            {
                ent.Comp.origin.RemoveAt(i);
                continue;
            }

            var matched = false;
            foreach (var flavor in target.Comp.flavours)
            {
                if (ev.Flavors.Contains(flavor))
                {
                    matched = true;
                    break;
                }
            }

            if (!matched)
                continue;

            target.Comp.experienced++;
            _monitor.NotifyProgressChanged(target.Owner);

            if (IsObjectiveInactive(target.Owner))
            {
                ent.Comp.origin.RemoveAt(i);
            }
        }

        if (ent.Comp.origin.Count == 0)
            RemCompDeferred<ExperienceFlavourObjectiveTrackerComponent>(ent);
    }

    [SubscribeLocalEvent]
    private void AfterAssignExperience(Entity<ExperienceFlavourObjectiveComponent> ent, ref ObjectiveAfterAssignEvent args)
    {
        if (args.Mind.CurrentEntity is EntityUid valid && !TerminatingOrDeleted(valid))
        {
            ent.Comp.TrackedEntity = valid;
            var tracker = EnsureComp<ExperienceFlavourObjectiveTrackerComponent>(valid);
            if (!tracker.origin.Contains(ent))
                tracker.origin.Add(ent);
        }
    }

    [SubscribeLocalEvent]
    private void OnExperienceObjectiveShutdown(Entity<ExperienceFlavourObjectiveComponent> ent, ref ComponentShutdown args)
    {
        if (ent.Comp.TrackedEntity is not { } tracked ||
            TerminatingOrDeleted(tracked) ||
            !TryComp<ExperienceFlavourObjectiveTrackerComponent>(tracked, out var tracker))
            return;

        tracker.origin.RemoveAll(x => x.Owner == ent.Owner || TerminatingOrDeleted(x.Owner) || EntityManager.IsQueuedForDeletion(x.Owner));
        if (tracker.origin.Count == 0)
            RemCompDeferred<ExperienceFlavourObjectiveTrackerComponent>(tracked);
    }

    private bool IsObjectiveInactive(EntityUid uid)
    {
        return TerminatingOrDeleted(uid) || EntityManager.IsQueuedForDeletion(uid) || !_activeMonitorQuery.HasComp(uid);
    }
}
