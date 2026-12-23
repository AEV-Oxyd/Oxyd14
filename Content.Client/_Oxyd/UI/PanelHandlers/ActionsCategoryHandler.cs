using Content.Client.Actions;
using Content.Shared.Actions.Components;
using Robust.Client.Player;

namespace Content.Client._Oxyd.UI.PanelHandlers;

/// <summary>
/// Availability handler for the "Actions" category.
/// Listens for local player attachment/detachment and action set changes, and evaluates
/// each entry individually.
/// </summary>
public sealed partial class ActionsCategoryHandler : StatPanelCategoryHandler
{
    public const string CategoryName = "Actions";

    [Dependency] private IEntityManager _entityManager = default!;
    [Dependency] private IEntitySystemManager _entitySystemManager = default!;
    [Dependency] private IPlayerManager _playerManager = default!;

    private ActionsSystem? _actionsSystem;

    public override string Category => CategoryName;

    public ActionsCategoryHandler()
    {
        IoCManager.InjectDependencies(this);
    }

    protected override void OnActivate(StatusPanelSystem panelSystem)
    {
        _playerManager.LocalPlayerAttached += OnLocalPlayerChanged;
        _playerManager.LocalPlayerDetached += OnLocalPlayerChanged;

        if (_entitySystemManager.TryGetEntitySystem<ActionsSystem>(out var actionsSystem))
        {
            _actionsSystem = actionsSystem;
            _actionsSystem.OnActionAdded += OnActionChanged;
            _actionsSystem.OnActionRemoved += OnActionChanged;
            _actionsSystem.ActionsUpdated += NotifyAvailabilityChanged;
        }
    }

    protected override void OnDeactivate()
    {
        _playerManager.LocalPlayerAttached -= OnLocalPlayerChanged;
        _playerManager.LocalPlayerDetached -= OnLocalPlayerChanged;

        if (_actionsSystem != null)
        {
            _actionsSystem.OnActionAdded -= OnActionChanged;
            _actionsSystem.OnActionRemoved -= OnActionChanged;
            _actionsSystem.ActionsUpdated -= NotifyAvailabilityChanged;
            _actionsSystem = null;
        }
    }

    public override bool IsEntryAvailable(StatPanelEntry entry)
    {
        if (entry.IsAvailable != null)
            return entry.IsAvailable();

        return _playerManager.LocalEntity is { } entity &&
               _entityManager.HasComponent<ActionsComponent>(entity);
    }

    private void OnLocalPlayerChanged(EntityUid _)
    {
        NotifyAvailabilityChanged();
    }

    private void OnActionChanged(EntityUid _)
    {
        NotifyAvailabilityChanged();
    }
}
