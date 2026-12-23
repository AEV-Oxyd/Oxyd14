using Content.Client.Sandbox;

namespace Content.Client._Oxyd.UI.PanelHandlers;

/// <summary>
/// Availability handler for the "OOC" category.
/// Listens for sandbox availability changes and evaluates each OOC entry individually.
/// </summary>
public sealed partial class OocCategoryHandler : StatPanelCategoryHandler
{
    public const string CategoryName = "OOC";

    [Dependency] private IEntitySystemManager _entitySystemManager = default!;

    private SandboxSystem? _sandboxSystem;

    public override string Category => CategoryName;

    public OocCategoryHandler()
    {
        IoCManager.InjectDependencies(this);
    }

    protected override void OnActivate(StatusPanelSystem panelSystem)
    {
        if (_entitySystemManager.TryGetEntitySystem<SandboxSystem>(out var sandboxSystem))
        {
            _sandboxSystem = sandboxSystem;
            _sandboxSystem.SandboxEnabled += NotifyAvailabilityChanged;
            _sandboxSystem.SandboxDisabled += NotifyAvailabilityChanged;
        }
    }

    protected override void OnDeactivate()
    {
        if (_sandboxSystem != null)
        {
            _sandboxSystem.SandboxEnabled -= NotifyAvailabilityChanged;
            _sandboxSystem.SandboxDisabled -= NotifyAvailabilityChanged;
            _sandboxSystem = null;
        }
    }
}
