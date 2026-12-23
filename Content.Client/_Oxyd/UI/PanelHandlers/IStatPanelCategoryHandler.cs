namespace Content.Client._Oxyd.UI.PanelHandlers;

/// <summary>
/// Manages availability evaluation and change triggers for a single <see cref="StatPanel"/> category.
/// Each category handler subscribes to its own domain triggers and determines availability for each
/// individual <see cref="StatPanelEntry"/> in its category.
/// </summary>
public interface IStatPanelCategoryHandler
{
    /// <summary>
    /// The category name managed by this handler (e.g. "IC", "OOC", "Actions", "Admin").
    /// </summary>
    string Category { get; }

    /// <summary>
    /// Raised by the handler when one of its triggers fires and entry availability in <see cref="Category"/>
    /// should be re-evaluated.
    /// </summary>
    event Action<string>? AvailabilityChanged;

    /// <summary>
    /// Called when the handler becomes active in gameplay so it can subscribe to its triggers.
    /// </summary>
    void Activate(StatusPanelSystem panelSystem);

    /// <summary>
    /// Called when leaving gameplay or unregistering so the handler can clean up its trigger subscriptions.
    /// </summary>
    void Deactivate();

    /// <summary>
    /// Determines whether an individual entry in this category is currently available.
    /// </summary>
    bool IsEntryAvailable(StatPanelEntry entry);
}

/// <summary>
/// Base class for <see cref="IStatPanelCategoryHandler"/> implementations.
/// </summary>
public abstract class StatPanelCategoryHandler : IStatPanelCategoryHandler
{
    public abstract string Category { get; }

    public event Action<string>? AvailabilityChanged;

    private bool _active;
    private bool _dependenciesInjected;

    protected void EnsureDependenciesInjected()
    {
        if (_dependenciesInjected)
            return;

        IoCManager.Resolve<IEntitySystemManager>().DependencyCollection.InjectDependencies(this);
        _dependenciesInjected = true;
    }

    public void Activate(StatusPanelSystem panelSystem)
    {
        if (_active)
            return;

        EnsureDependenciesInjected();
        _active = true;
        OnActivate(panelSystem);
    }

    public void Deactivate()
    {
        if (!_active)
            return;

        _active = false;
        OnDeactivate();
    }

    public virtual bool IsEntryAvailable(StatPanelEntry entry)
    {
        return entry.IsAvailable?.Invoke() ?? true;
    }

    protected virtual void OnActivate(StatusPanelSystem panelSystem)
    {
    }

    protected virtual void OnDeactivate()
    {
    }

    protected void NotifyAvailabilityChanged()
    {
        AvailabilityChanged?.Invoke(Category);
    }
}

/// <summary>
/// Fallback handler used for categories that have not registered a specialized handler.
/// Evaluates each entry's own <see cref="StatPanelEntry.IsAvailable"/> predicate if present.
/// </summary>
public sealed class DefaultStatPanelCategoryHandler : StatPanelCategoryHandler
{
    public override string Category { get; }

    public DefaultStatPanelCategoryHandler(string category)
    {
        Category = category;
    }
}
