namespace Content.Shared._Oxyd.Computers;

/// <summary>
/// A single prioritized interaction step evaluated by <see cref="InteractionPriorityPipeline"/>.
/// </summary>
public readonly record struct InteractionPriorityEntry(
    Func<bool> ShouldDo,
    Action Do,
    Func<bool> StopHere);

/// <summary>
/// Priority-ordered interaction dispatcher holding <see cref="Dictionary{TKey,TValue}"/> buckets keyed by
/// integer priority (lower runs first). Each entry provides a predicate (<c>ShouldDo</c>), an action (<c>Do</c>),
/// and a propagation stop predicate/flag (<c>StopHere</c>). For example, passive scanner interactions set
/// <c>StopHere = false</c> so subsequent tool/probe interactions still run.
/// </summary>
public sealed class InteractionPriorityPipeline
{
    private readonly Dictionary<int, List<InteractionPriorityEntry>> _entries = new();

    public void Register(int priority, Func<bool> shouldDo, Action doAction, bool stopHere = true)
    {
        Register(priority, shouldDo, doAction, () => stopHere);
    }

    public void Register(int priority, Func<bool> shouldDo, Action doAction, Func<bool> stopHere)
    {
        if (!_entries.TryGetValue(priority, out var bucket))
        {
            bucket = new List<InteractionPriorityEntry>();
            _entries[priority] = bucket;
        }

        bucket.Add(new InteractionPriorityEntry(shouldDo, doAction, stopHere));
    }

    /// <summary>
    /// Executes all registered entries in ascending priority order, stopping early when an executed entry's
    /// <see cref="InteractionPriorityEntry.StopHere"/> returns <c>true</c>.
    /// </summary>
    /// <returns><c>true</c> if any executed entry requested stopping further interaction propagation.</returns>
    public bool Execute()
    {
        if (_entries.Count == 0)
            return false;

        var priorities = new List<int>(_entries.Keys);
        priorities.Sort();

        foreach (var priority in priorities)
        {
            var bucket = _entries[priority];
            foreach (var entry in bucket)
            {
                if (!entry.ShouldDo())
                    continue;

                entry.Do();

                if (entry.StopHere())
                    return true;
            }
        }

        return false;
    }

    public void Clear() => _entries.Clear();
}
