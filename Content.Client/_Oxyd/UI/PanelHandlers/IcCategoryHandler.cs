using Content.Client.Ghost;
using Content.Shared.Ghost.Components;
using Robust.Client.Player;

namespace Content.Client._Oxyd.UI.PanelHandlers;

/// <summary>
/// Availability handler for the "IC" category.
/// Listens for local player attachment/detachment and ghost state changes, and evaluates
/// each IC entry individually.
/// </summary>
public sealed partial class IcCategoryHandler : StatPanelCategoryHandler
{
    public const string CategoryName = "IC";

    [Dependency] private IEntityManager _entityManager = default!;
    [Dependency] private IEntitySystemManager _entitySystemManager = default!;
    [Dependency] private IPlayerManager _playerManager = default!;

    private GhostSystem? _ghostSystem;

    public override string Category => CategoryName;

    public IcCategoryHandler()
    {
        IoCManager.InjectDependencies(this);
    }

    protected override void OnActivate(StatusPanelSystem panelSystem)
    {
        _playerManager.LocalPlayerAttached += OnLocalPlayerChanged;
        _playerManager.LocalPlayerDetached += OnLocalPlayerChanged;

        if (_entitySystemManager.TryGetEntitySystem<GhostSystem>(out var ghostSystem))
        {
            _ghostSystem = ghostSystem;
            _ghostSystem.PlayerAttached += OnGhostChanged;
            _ghostSystem.PlayerRemoved += OnGhostChanged;
            _ghostSystem.PlayerDetached += OnGhostDetached;
            _ghostSystem.PlayerUpdated += OnGhostChanged;
        }
    }

    protected override void OnDeactivate()
    {
        _playerManager.LocalPlayerAttached -= OnLocalPlayerChanged;
        _playerManager.LocalPlayerDetached -= OnLocalPlayerChanged;

        if (_ghostSystem != null)
        {
            _ghostSystem.PlayerAttached -= OnGhostChanged;
            _ghostSystem.PlayerRemoved -= OnGhostChanged;
            _ghostSystem.PlayerDetached -= OnGhostDetached;
            _ghostSystem.PlayerUpdated -= OnGhostChanged;
            _ghostSystem = null;
        }
    }

    public override bool IsEntryAvailable(StatPanelEntry entry)
    {
        if (entry.IsAvailable != null)
            return entry.IsAvailable();

        return _playerManager.LocalEntity is { } entity &&
               !_entityManager.HasComponent<GhostComponent>(entity);
    }

    private void OnLocalPlayerChanged(EntityUid _)
    {
        NotifyAvailabilityChanged();
    }

    private void OnGhostChanged(GhostComponent _)
    {
        NotifyAvailabilityChanged();
    }

    private void OnGhostDetached()
    {
        NotifyAvailabilityChanged();
    }
}
