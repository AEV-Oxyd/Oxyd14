using Content.Server.Objectives;
using Content.Shared._Oxyd.Framework.Objectives;
using Content.Shared.Mind;
using Content.Shared.Objectives.Components;

namespace Content.Server._Oxyd.Framework.Objectives;

[ByRefEvent]
public readonly record struct ObjectiveCompletedEvent(Entity<MindComponent> Mind);

[ByRefEvent]
public readonly record struct ObjectiveProgressChangedEvent(EntityUid Objective, float Progress);

/// <summary>
/// Event-driven monitor for Oxyd objectives that emits progress and completion events without per-tick polling.
/// </summary>
public sealed partial class OxydObjectiveMonitorSystem : EntitySystem
{
    [Dependency] private ObjectivesSystem _objectives = default!;

    private EntityQuery<ObjectiveEventOnCompleteComponent> _monitorQuery;

    private const float CompletionThreshold = 0.999f;

    public override void Initialize()
    {
        base.Initialize();
        _monitorQuery = GetEntityQuery<ObjectiveEventOnCompleteComponent>();
    }

    [SubscribeLocalEvent]
    private void OnAssign(Entity<ObjectiveEventOnCompleteComponent> ent, ref ObjectiveAssignedEvent args)
    {
        ent.Comp.Mind = (args.MindId, args.Mind);
    }

    /// <summary>
    /// Evaluates objective progress and raises <see cref="ObjectiveProgressChangedEvent"/> and, once complete,
    /// <see cref="ObjectiveCompletedEvent"/>.
    /// </summary>
    public void NotifyProgressChanged(EntityUid objectiveUid)
    {
        if (TerminatingOrDeleted(objectiveUid) || !_monitorQuery.TryComp(objectiveUid, out var comp))
            return;

        if (TerminatingOrDeleted(comp.Mind.Owner))
            return;

        var progress = _objectives.GetProgress(objectiveUid, comp.Mind);
        if (progress is null)
            return;

        var clamped = Math.Clamp(progress.Value, 0f, 1f);

        var progressEv = new ObjectiveProgressChangedEvent(objectiveUid, clamped);
        RaiseLocalEvent(objectiveUid, ref progressEv);
        if (comp.Mind.Comp.OwnedEntity is { } owned && !TerminatingOrDeleted(owned))
        {
            RaiseLocalEvent(owned, ref progressEv);
        }

        if (clamped >= CompletionThreshold)
        {
            var mind = comp.Mind;
            RemComp<ObjectiveEventOnCompleteComponent>(objectiveUid);

            var completedEv = new ObjectiveCompletedEvent(mind);
            RaiseLocalEvent(objectiveUid, ref completedEv);
        }
    }
}
